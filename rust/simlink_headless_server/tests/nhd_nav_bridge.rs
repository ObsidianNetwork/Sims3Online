#![forbid(unsafe_code)]
//! Cleanroom unit and TCP integration tests for `nhd_nav_bridge` and DBPF multi-lot routing.

pub mod common;

use std::collections::BTreeMap;
use std::net::TcpListener;

use sim96_kernel_cleanroom::iworld_spatial::{DoorPortal, FloorCell, FloorSurfaceKind, LotLocation, LotSpatial, WorldSpatialStore};
use sim96_kernel_cleanroom::live_navigation::LiveNavigation;
use sim96_kernel_cleanroom::nhd_world::{
    NhdLotRecord, NhdLotRoom, NhdWorldSnapshot, WorldGridSummary, WorldStreamInfo,
};
use sim96_kernel_cleanroom::routing_astar::{NavGraph, SimNav, PATHTYPE_DOOR_PORTAL};
use sim96_kernel_cleanroom::{KernelError, ObjectGuid, SimId};
use simlink_headless_server::messages::{dec_list, hex_decode, hex_encode};
use simlink_headless_server::nhd_nav_bridge::{project_nhd_to_simnav, NhdNavBridgeError};
use simlink_headless_server::serve::RunningServer;
use simlink_headless_server::static_bootstrap::{
    StaticBootstrapDriver, DEFAULT_ACTOR_ALICE, DEFAULT_ACTOR_BOB,
};
use simlink_headless_server::{decode_event, split};

fn multi_lot_snapshot() -> NhdWorldSnapshot {
    let mut lots = BTreeMap::new();
    lots.insert(
        501,
        NhdLotRecord {
            lot_id: 501,
            version: 69,
            name: "AlphaLot".into(),
            address: "10 Bridge Ave".into(),
            description: "Multi-room multi-story lot".into(),
            origin_xz_mm: [100_000, 200_000],
            elevation_mm: 40_000,
            rotation_millirad: 0,
            width_tiles: 30,
            depth_tiles: 20,
            level_count: 2,
            rooms: vec![
                NhdLotRoom { room_id: 1, flags: 1 },
                NhdLotRoom { room_id: 2, flags: 2 },
            ],
        },
    );
    lots.insert(
        502,
        NhdLotRecord {
            lot_id: 502,
            version: 69,
            name: "BetaLot".into(),
            address: "20 Bridge Ave".into(),
            description: "Distant lot at lower elevation".into(),
            origin_xz_mm: [300_000, 400_000],
            elevation_mm: 36_000,
            rotation_millirad: 0,
            width_tiles: 20,
            depth_tiles: 20,
            level_count: 1,
            rooms: vec![NhdLotRoom { room_id: 3, flags: 1 }],
        },
    );
    NhdWorldSnapshot {
        stream_info: Some(WorldStreamInfo {
            stream_version: 1,
            engine_tag: "0.Cleanroom-1.0".into(),
            content_tag: "1.Test.1".into(),
            world_file: "CleanroomMultiLot.world".into(),
            world_seed: 0x1122_3344_5566_7788,
        }),
        save_meta: None,
        world_grid: Some(WorldGridSummary {
            version: 1,
            declared_lot_count: 2,
            residential_lot_count: 2,
            commercial_lot_count: 0,
            household_count: 2,
            world_width: 512,
            world_depth: 512,
        }),
        lots,
        layers: Vec::new(),
        world_object_index: Vec::new(),
        script_object_count: 5,
        sim_description_ids: vec![101, 102],
        door_portal_state_count: 2,
        decoded_record_count: 0,
        unrecognized_record_count: 0,
        fingerprint: 0,
    }
}

#[test]
fn projects_multilot_nhd_into_valid_simnav_with_cross_lot_and_upper_story_routes() {
    let snap = multi_lot_snapshot();
    let spatial = snap.to_spatial_store().unwrap();
    let actors = [(DEFAULT_ACTOR_ALICE, SimId(2)), (DEFAULT_ACTOR_BOB, SimId(3))];

    let proj_a = project_nhd_to_simnav(&snap, &spatial, 1, 1, &actors, &[]).unwrap();
    let proj_b = project_nhd_to_simnav(&snap, &spatial, 1, 1, &actors, &[]).unwrap();

    // Byte-identical deterministic output.
    assert_eq!(proj_a.simnav_bytes, proj_b.simnav_bytes);
    assert!(SimNav::load(&proj_a.simnav_bytes).is_ok());

    assert_eq!(proj_a.stats.lot_count, 2);
    assert!(proj_a.stats.cross_lot_portal_count >= 2);
    assert!(proj_a.stats.door_portal_count >= 1);
    assert!(proj_a.stats.world_transit_cell_count >= 1);

    let start_cell = proj_a.cell_for_lot_room(501, 1, 0).expect("lot 501 room 1");
    let upper_cell = proj_a.cell_for_lot_room(501, 0, 1).expect("lot 501 upper level");
    let goal_cell = proj_a.cell_for_lot_room(502, 3, 0).expect("lot 502 room 3");

    // Cross-lot route: Lot 501 Room 1 -> Lot 501 Room 2 (door) -> World transit -> Lot 502 Room 3.
    let cross_plan = proj_a
        .plan_cell_route(SimId(2), start_cell, goal_cell, 0)
        .expect("cross-lot A* route succeeds");
    assert!(cross_plan.cells.len() >= 4, "{:?}", cross_plan.cells);
    assert_eq!(cross_plan.cells.first().copied(), Some(start_cell));
    assert_eq!(cross_plan.cells.last().copied(), Some(goal_cell));
    assert!(
        cross_plan
            .legs
            .iter()
            .any(|l| l.path_type == PATHTYPE_DOOR_PORTAL && l.door_id != 0),
        "expected room door crossing in multi-lot route: {:?}",
        cross_plan.legs
    );
    assert_eq!(
        NavGraph::plan_hash(&cross_plan),
        NavGraph::plan_hash(&proj_b.plan_cell_route(SimId(2), start_cell, goal_cell, 0).unwrap())
    );

    // Upper-story route on Lot 501.
    let stair_plan = proj_a
        .plan_cell_route(SimId(2), start_cell, upper_cell, 0)
        .expect("upper-story A* route succeeds");
    assert_eq!(stair_plan.cells.last().copied(), Some(upper_cell));
}

#[test]
fn respects_locked_doors_overlapping_aabbs_and_adjacent_unequal_elevations() {
    // 1. Explicit locked door blocks route until key is held.
    let mut snap = multi_lot_snapshot();
    snap.lots.remove(&502);
    let mut spatial = snap.to_spatial_store().unwrap();
    spatial
        .add_door(DoorPortal {
            door_id: ObjectGuid(9001),
            lot_id: 501,
            room_a: 1,
            room_b: 2,
            level_a: 0,
            level_b: 0,
            lock_key: 42,
            locked: true,
        })
        .unwrap();
    let actors = [(DEFAULT_ACTOR_ALICE, SimId(2))];
    let locked_proj = project_nhd_to_simnav(&snap, &spatial, 1, 1, &actors, &[]).unwrap();
    let c1 = locked_proj.cell_for_lot_room(501, 1, 0).unwrap();
    let c2 = locked_proj.cell_for_lot_room(501, 2, 0).unwrap();
    assert_eq!(
        locked_proj.plan_cell_route(SimId(2), c1, c2, 0),
        Err(KernelError::PortalLocked)
    );
    let unlocked_proj = project_nhd_to_simnav(&snap, &spatial, 1, 1, &actors, &[42]).unwrap();
    assert!(unlocked_proj.plan_cell_route(SimId(2), c1, c2, 0).is_ok());

    // 2. Adjacent lots with unequal elevations + partially overlapping AABB lots validate cleanly.
    let mut edge_store = WorldSpatialStore::new(0);
    let mut lot_a = LotSpatial::new_axis_aligned(10, [0, 0], 10, 10, 1_000, 10_000).unwrap();
    lot_a
        .cells
        .insert(LotLocation { x: 0, z: 0, level: 0 }, FloorCell::new(10_000, 1, FloorSurfaceKind::SolidFloor));
    // Directly touching lot_a along X=10_000 mm, but at different elevation 15_000 mm.
    let mut lot_b = LotSpatial::new_axis_aligned(20, [10_000, 0], 10, 10, 1_000, 15_000).unwrap();
    lot_b
        .cells
        .insert(LotLocation { x: 0, z: 0, level: 0 }, FloorCell::new(15_000, 1, FloorSurfaceKind::SolidFloor));
    // Overlapping AABB lot (simulating rotated lot bounding box overlap) that trims cleanly.
    let mut lot_c = LotSpatial::new_axis_aligned(30, [5_000, 5_000], 20, 20, 1_000, 12_000).unwrap();
    lot_c
        .cells
        .insert(LotLocation { x: 0, z: 0, level: 0 }, FloorCell::new(12_000, 1, FloorSurfaceKind::SolidFloor));
    edge_store.add_lot(lot_a).unwrap();
    edge_store.add_lot(lot_b).unwrap();
    edge_store.add_lot(lot_c).unwrap();

    let empty_snap = NhdWorldSnapshot {
        stream_info: None,
        save_meta: None,
        world_grid: None,
        lots: BTreeMap::new(),
        layers: Vec::new(),
        world_object_index: Vec::new(),
        script_object_count: 0,
        sim_description_ids: Vec::new(),
        door_portal_state_count: 0,
        decoded_record_count: 0,
        unrecognized_record_count: 0,
        fingerprint: 7,
    };
    let edge_proj = project_nhd_to_simnav(&empty_snap, &edge_store, 1, 1, &actors, &[]).unwrap();
    let mut live = LiveNavigation::default();
    live.invalidate(1, false);
    live.install(&edge_proj.simnav_bytes, edge_proj.bindings.clone())
        .unwrap();

    let ca = edge_proj.first_cell_for_lot(10).unwrap();
    let cb = edge_proj.first_cell_for_lot(20).unwrap();
    let cc = edge_proj.first_cell_for_lot(30).unwrap();
    assert!(edge_proj.plan_cell_route(SimId(2), ca, cb, 0).is_ok());
    assert!(edge_proj.plan_cell_route(SimId(2), ca, cc, 0).is_ok());

    // Empty spatial store fails closed with NoLots.
    assert_eq!(
        project_nhd_to_simnav(&empty_snap, &WorldSpatialStore::new(0), 1, 1, &actors, &[]).err(),
        Some(NhdNavBridgeError::NoLots)
    );
}

#[test]
fn tcp_server_booted_from_multilot_dbpf_walks_between_lots_and_coordinates_doors() {
    let dbpf_bytes = multi_lot_snapshot().to_dbpf_bytes(true);
    let server = RunningServer::start_configured(
        TcpListener::bind("127.0.0.1:0").unwrap(),
        None,
        move || StaticBootstrapDriver::from_dbpf_bytes(&dbpf_bytes).map_err(std::io::Error::other),
        8,
        Default::default(),
    )
    .unwrap();

    let mut c1 = common::Peer::connect(&server);
    let mut c2 = common::Peer::connect(&server);

    assert!(c1
        .exchange(&format!("CMD|1|JoinSession|1|1|{}|~", hex_encode("Alice")))
        .starts_with("ACK|1|JoinSession|"));
    assert!(c2
        .exchange(&format!("CMD|1|JoinSession|1|2|{}|~", hex_encode("Bob")))
        .starts_with("ACK|1|JoinSession|"));
    assert_eq!(c1.exchange("CMD|2|SetClientRole|2|1|Server"), "ACK|2|SetClientRole");
    assert_eq!(c2.exchange("CMD|2|SetClientRole|2|2|Client"), "ACK|2|SetClientRole");
    assert_eq!(
        c1.exchange(&format!("CMD|3|ClaimSim|3|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_ALICE}")
    );
    assert_eq!(
        c2.exchange(&format!("CMD|3|ClaimSim|3|2|{DEFAULT_ACTOR_BOB}")),
        format!("ACK|3|ClaimSim|{DEFAULT_ACTOR_BOB}")
    );

    // Alice starts on Lot 501 Room 1 (cell 0) and walks across Lot 501->World->Lot 502 Room 3 (cell 3).
    let walk1 = c1.exchange(&format!("CMD|4|NavigateAStar|4|1|{DEFAULT_ACTOR_ALICE}|3|0"));
    assert!(walk1.starts_with("ACK|4|NavigateAStar|legs="), "{walk1}");

    let mut anim1 = None;
    for _ in 0..16 {
        if let Some(line) = c1.next() {
            if let Ok(ev) = split(line.as_bytes()).and_then(|f| decode_event(&f)) {
                if ev.kind == "SimAnimation" {
                    anim1 = Some(
                        dec_list(&ev.fields[0])
                            .unwrap()
                            .into_iter()
                            .map(|h| hex_decode(&h).unwrap())
                            .collect::<Vec<_>>(),
                    );
                    break;
                }
            }
        }
    }
    let anim1 = anim1.expect("SimAnimation broadcast");
    assert!(
        anim1.iter().any(|l| l.contains("|2147483648|")),
        "expected door Through leg in DBPF multi-lot walk: {anim1:?}"
    );
    assert_eq!(
        c1.exchange(&format!("CMD|5|QuerySimPose|5|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|5|QuerySimPose|{DEFAULT_ACTOR_ALICE}|310000|36000|410000|502|3|0|active=0")
    );

    // Return walk by world XYZ coordinates back to Lot 501 Room 1 (107500, 40000, 210000 mm).
    let walk2 = c1.exchange(&format!(
        "CMD|6|NavigateAStar|6|1|{DEFAULT_ACTOR_ALICE}|107500|40000|210000|0"
    ));
    assert!(walk2.starts_with("ACK|6|NavigateAStar|legs="), "{walk2}");
    assert_eq!(
        c1.exchange(&format!("CMD|7|QuerySimPose|7|1|{DEFAULT_ACTOR_ALICE}")),
        format!("ACK|7|QuerySimPose|{DEFAULT_ACTOR_ALICE}|107500|40000|210000|501|1|0|active=0")
    );

    server.shutdown().unwrap();
}
