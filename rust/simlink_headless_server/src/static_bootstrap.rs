#![forbid(unsafe_code)]
//! Zero-TS3W static-bootstrap driver for deterministic offline headless walks.
//!
//! Installs a memory-only multi-room `SIMNAV01` navmesh and authored `Bindings`
//! directly into [`AuthorityWorld`] (zero `.simnav` files written to disk, zero
//! `simlink_bridge` or native `TS3W.exe` process dependency) and serves the
//! public session, world bootstrap, Sim claim, client role, and `NavigateAStar`
//! walk verbs while failing closed on TS3W-only verbs.

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::fmt;
use std::io;
use std::path::Path;

use sim96_kernel_cleanroom::dbpf::{DbpfArchive, DbpfError, DbpfSummary};
use sim96_kernel_cleanroom::iworld_spatial::{SpatialError, WorldSpatialStore};
use sim96_kernel_cleanroom::nhd_world::{NhdDecodeError, NhdWorldDecoder, NhdWorldSnapshot};
use sim96_kernel_cleanroom::kernel_iface::{LockingPolicy, SlotIndex, SlotReservation, SlotReservationStore};
use sim96_kernel_cleanroom::live_navigation::{
    Bindings, CellBinding, InputError, PortalBinding, Provenance, Request as NavRequest, Snapshot,
};
use sim96_kernel_cleanroom::routing_astar::{
    NavCell, NavGraph, NavHeader, NavPortal, NavRoom, NavVertex, RoutePlan, SimNav,
    FLAG_ALLOW_WATER, NAV_FLAG_PORTALS_BIDIRECTIONAL, NAV_FORMAT_VERSION, NAV_MAGIC,
    PATHTYPE_DOOR_PORTAL, PATHTYPE_SIM_PATH,
};
use sim96_kernel_cleanroom::runtime_bridge::AuthorityWorld;
use sim96_kernel_cleanroom::walk_coordination::WalkStepEvent;
use sim96_kernel_cleanroom::wan_transport::RoleTag;
use sim96_kernel_cleanroom::wire::PlayerId;
use sim96_kernel_cleanroom::{KernelError, ObjectGuid, SimId};

use crate::idmap::IdMap;
use crate::messages::{self as m, Ack, Command, ErrFrame, RefusalCode};
use crate::nhd_nav_bridge::{
    project_nhd_to_simnav, LotNavTarget, NhdNavBridgeError, NhdNavStats,
};
use crate::routing::RoutedEvent;
use crate::snapshot::{Object as SnapshotObject, Sim as SnapshotSim, Snapshot as WorldSnapshot};
use crate::transport::{DriverError, GameDriver};
use crate::wire_v1 as w;
use crate::world_save::{WorldSave, WorldSaveFile};

pub const STATIC_LOT_ID: u64 = 100;
pub const STATIC_WORLD_NAME: &str = "StaticBootstrap";
pub const STATIC_SAVE_NAME: &str = "StaticBootstrap";
pub const DEFAULT_ACTOR_ALICE: u64 = 1001;
pub const DEFAULT_ACTOR_BOB: u64 = 1002;
pub const DEFAULT_UNCLAIMED_CHARLIE: u64 = 1003;
pub const DEFAULT_VISIBLE_UNCLAIMED_BASE: u64 = 20_001;
pub const DOOR_LIVING_TO_HALLWAY: u64 = 7001;
pub const DOOR_HALLWAY_TO_STUDY: u64 = 7002;
const STATIC_NAV_EPOCH: u64 = 1;
const MAX_DBPF_SEEDED_UNCLAIMED: usize = 16;
const DEFAULT_POSTURE_STANDING: &str = "StandingPosture";
const DEFAULT_POSTURE_WALKING: &str = "WalkingPosture";
const SYNTHETIC_VISIBLE_BUFF_GUID: u64 = 0x5000_0001;

#[derive(Clone, Debug, PartialEq)]
struct SimPose {
    xyz_mm: [i32; 3],
    identity: (u64, u64, i16),
    name: String,
    household_id: u64,
    description_id: u64,
    posture_container: u64,
    posture_type: String,
    motives: [f32; 6],
    buffs: BTreeSet<(u64, u64)>,
}

impl SimPose {
    fn new_resident(
        wire_sim: u64,
        description_id: u64,
        name: String,
        household_id: u64,
        xyz_mm: [i32; 3],
        identity: (u64, u64, i16),
        variant: usize,
    ) -> Self {
        let delta = ((variant % 5) as f32) * 3.0;
        let motives = [
            80.0 - delta,
            75.0 - delta,
            85.0 - delta,
            70.0 + delta,
            90.0 - delta,
            65.0 + delta,
        ];
        let buffs = BTreeSet::from([(SYNTHETIC_VISIBLE_BUFF_GUID + variant as u64, wire_sim)]);
        Self {
            xyz_mm,
            identity,
            name,
            household_id,
            description_id,
            posture_container: wire_sim,
            posture_type: DEFAULT_POSTURE_STANDING.into(),
            motives,
            buffs,
        }
    }

    fn from_spawn(wire_sim: u64, xyz_mm: [i32; 3], identity: (u64, u64, i16)) -> Self {
        Self::new_resident(
            wire_sim,
            wire_sim,
            format!("Sim{wire_sim}"),
            1,
            xyz_mm,
            identity,
            0,
        )
    }

    fn position_m(&self) -> [f32; 3] {
        [
            self.xyz_mm[0] as f32 / 1000.0,
            self.xyz_mm[1] as f32 / 1000.0,
            self.xyz_mm[2] as f32 / 1000.0,
        ]
    }
}

/// Build the cleanroom 3-room, 6-cell, 2-door `SIMNAV01` navmesh + authored `Bindings` in memory.
///
/// Layout (all cells 200 cm x 200 cm on lot 100, level 0):
/// - Room 0 (Entry): cell 0 `[0..200, 0..200]` <-> cell 1 `[200..400, 0..200]`
/// - Portal 1 (door `7001`): cell 1 <-> cell 2
/// - Room 1 (Hallway): cell 2 `[400..600, 0..200]` <-> cell 3 `[600..800, 0..200]`
/// - Portal 3 (door `7002`): cell 3 <-> cell 4
/// - Room 2 (Study): cell 4 `[800..1000, 0..200]` <-> cell 5 `[1000..1200, 0..200]`
fn build_static_nav() -> (SimNav, Vec<u8>, Bindings) {
    let rooms = vec![
        NavRoom { room_id: 0, level: 0, portal_first: 0, portal_len: 2, cell_first: 0, cell_len: 2, reserved: 0 },
        NavRoom { room_id: 1, level: 0, portal_first: 1, portal_len: 3, cell_first: 2, cell_len: 2, reserved: 0 },
        NavRoom { room_id: 2, level: 0, portal_first: 3, portal_len: 2, cell_first: 4, cell_len: 2, reserved: 0 },
    ];
    let mut cells = Vec::with_capacity(6);
    let mut vertices = Vec::with_capacity(24);
    let mut cell_bindings = Vec::with_capacity(6);
    for i in 0..6u32 {
        let x0 = i as i32 * 200;
        let room_id = i / 2;
        vertices.extend([
            NavVertex { x_cm: x0, y_cm: 0, z_cm: 0 },
            NavVertex { x_cm: x0, y_cm: 0, z_cm: 200 },
            NavVertex { x_cm: x0 + 200, y_cm: 0, z_cm: 200 },
            NavVertex { x_cm: x0 + 200, y_cm: 0, z_cm: 0 },
        ]);
        let (portal_first, portal_len) = match i {
            0 => (0, 1),
            1 => (0, 2),
            2 => (1, 2),
            3 => (2, 2),
            4 => (3, 2),
            _ => (4, 1),
        };
        cells.push(NavCell {
            cell_id: i,
            room_id,
            vertex_first: (i * 4) as u16,
            vertex_len: 4,
            portal_first,
            portal_len,
            centroid_cm: [x0 + 100, 0, 100],
            flags: 0,
        });
        cell_bindings.push(CellBinding {
            cell_id: i,
            lot_id: STATIC_LOT_ID,
            room_id: u64::from(room_id),
            level: 0,
        });
    }
    let portals = vec![
        NavPortal {
            portal_id: 0, cell_a: 0, cell_b: 1, path_type: PATHTYPE_SIM_PATH, door_id: 0,
            jamb_a_cm: [200, 50], jamb_b_cm: [200, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
        },
        NavPortal {
            portal_id: 1, cell_a: 1, cell_b: 2, path_type: PATHTYPE_DOOR_PORTAL, door_id: DOOR_LIVING_TO_HALLWAY,
            jamb_a_cm: [400, 50], jamb_b_cm: [400, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
        },
        NavPortal {
            portal_id: 2, cell_a: 2, cell_b: 3, path_type: PATHTYPE_SIM_PATH, door_id: 0,
            jamb_a_cm: [600, 50], jamb_b_cm: [600, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
        },
        NavPortal {
            portal_id: 3, cell_a: 3, cell_b: 4, path_type: PATHTYPE_DOOR_PORTAL, door_id: DOOR_HALLWAY_TO_STUDY,
            jamb_a_cm: [800, 50], jamb_b_cm: [800, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
        },
        NavPortal {
            portal_id: 4, cell_a: 4, cell_b: 5, path_type: PATHTYPE_SIM_PATH, door_id: 0,
            jamb_a_cm: [1000, 50], jamb_b_cm: [1000, 150], portal_y_cm: 0, width_cm: 100, lock_key: 0,
        },
    ];
    let portal_bindings = vec![
        PortalBinding { portal_id: 0, object_id: 0, entry_slot: 0, exit_slot: 0, cross_lot: false },
        PortalBinding { portal_id: 1, object_id: DOOR_LIVING_TO_HALLWAY, entry_slot: 1, exit_slot: 2, cross_lot: false },
        PortalBinding { portal_id: 2, object_id: 0, entry_slot: 0, exit_slot: 0, cross_lot: false },
        PortalBinding { portal_id: 3, object_id: DOOR_HALLWAY_TO_STUDY, entry_slot: 3, exit_slot: 4, cross_lot: false },
        PortalBinding { portal_id: 4, object_id: 0, entry_slot: 0, exit_slot: 0, cross_lot: false },
    ];
    let nav = SimNav {
        header: NavHeader {
            magic: *NAV_MAGIC,
            format_version: NAV_FORMAT_VERSION,
            flags: NAV_FLAG_PORTALS_BIDIRECTIONAL,
            lot_id: STATIC_LOT_ID,
            world_seed: 1,
            ..NavHeader::default()
        },
        rooms,
        cells,
        portals,
        templates: Vec::new(),
        vertices,
    };
    let bytes = nav.to_bytes();
    let bindings = Bindings {
        schema_version: 1,
        epoch: STATIC_NAV_EPOCH,
        generation: 1,
        provenance: Provenance::Authored,
        cells: cell_bindings,
        portals: portal_bindings,
        keys_held: Vec::new(),
        obstacles: Vec::new(),
        actors: vec![
            (DEFAULT_ACTOR_ALICE, SimId(2)),
            (DEFAULT_ACTOR_BOB, SimId(3)),
        ],
    };
    (nav, bytes, bindings)
}

/// How [`StaticBootstrapDriver`] advances coordinated walks after `NavigateAStar`.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum WalkExecutionMode {
    /// Default `DEMO-SB-01` compatibility: steps the walk through `WalkCoordinator`
    /// until idle (stopping cleanly only if an external slot claim blocks a doorway).
    #[default]
    Immediate,
    /// Progressive tick-by-tick execution on each `poll_routed_events()` pump.
    Stepped,
    /// Deterministic lockstep progression driven by `AdvanceWalkTicks`.
    ManualStep,
}

/// Error loading or validating a DBPF v2.0 archive for [`StaticBootstrapDriver`].
#[derive(Debug)]
pub enum DbpfBootstrapError {
    Io(io::Error),
    Dbpf(DbpfError),
    NhdDecode(NhdDecodeError),
    Spatial(SpatialError),
    NavProjection(NhdNavBridgeError),
}

impl fmt::Display for DbpfBootstrapError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Io(err) => write!(f, "failed to read DBPF world file: {err}"),
            Self::Dbpf(err) => write!(f, "invalid DBPF world archive: {err}"),
            Self::NhdDecode(err) => write!(f, "failed to decode NHD world records: {err}"),
            Self::Spatial(err) => write!(f, "failed to project NHD spatial state: {err}"),
            Self::NavProjection(err) => write!(f, "failed to project NHD SIMNAV state: {err}"),
        }
    }
}

impl std::error::Error for DbpfBootstrapError {}

impl From<io::Error> for DbpfBootstrapError {
    fn from(err: io::Error) -> Self {
        Self::Io(err)
    }
}

impl From<DbpfError> for DbpfBootstrapError {
    fn from(err: DbpfError) -> Self {
        Self::Dbpf(err)
    }
}

impl From<NhdDecodeError> for DbpfBootstrapError {
    fn from(err: NhdDecodeError) -> Self {
        Self::NhdDecode(err)
    }
}

impl From<SpatialError> for DbpfBootstrapError {
    fn from(err: SpatialError) -> Self {
        Self::Spatial(err)
    }
}

impl From<NhdNavBridgeError> for DbpfBootstrapError {
    fn from(err: NhdNavBridgeError) -> Self {
        Self::NavProjection(err)
    }
}

/// Deterministic offline [`GameDriver`] backed by an in-memory multi-room `SIMNAV01`
/// installed into [`AuthorityWorld`]. Never touches disk or spawns `TS3W.exe`.
pub struct StaticBootstrapDriver {
    world: AuthorityWorld,
    nav: SimNav,
    simnav_bytes: Vec<u8>,
    bindings: Bindings,
    ids: IdMap,
    players: HashMap<i32, PlayerId>,
    sim_poses: BTreeMap<u64, SimPose>,
    pending_events: Vec<RoutedEvent>,
    request_connection: Option<crate::ConnId>,
    kernel_corr: u64,
    observed_tick: u64,
    snapshot_tick: i64,
    visible_probe_seq: u64,
    walk_mode: WalkExecutionMode,
    portal_yields_total: u64,
    external_slot_claims: BTreeMap<(u64, u32), SlotReservation>,
    spatial: WorldSpatialStore,
    dbpf_summary: Option<DbpfSummary>,
    nhd_snapshot: Option<NhdWorldSnapshot>,
    nhd_nav_stats: Option<NhdNavStats>,
    default_lot_id: u64,
    default_spawn: ([i32; 3], (u64, u64, i16)),
    lot_targets: Vec<LotNavTarget>,
    door_objects: Vec<(u64, [f32; 3], u64)>,
}

impl Default for StaticBootstrapDriver {
    fn default() -> Self {
        Self::new()
    }
}

impl StaticBootstrapDriver {
    #[must_use]
    pub fn new() -> Self {
        Self::build_with_dbpf(None, None, None).expect("static bootstrap navmesh must build cleanly")
    }

    /// Construct a [`StaticBootstrapDriver`] after validating, verifying, and
    /// decoding a DBPF v2.0 `.nhd` world archive in memory (zero `TS3W.exe` dependency).
    pub fn from_dbpf_bytes(bytes: &[u8]) -> Result<Self, DbpfBootstrapError> {
        let archive = DbpfArchive::parse(bytes)?;
        archive.verify_all_records()?;
        let summary = archive.summary();
        let snapshot = NhdWorldDecoder::decode(&archive)?;
        let decoded_spatial = if snapshot.lots.is_empty() {
            None
        } else {
            Some(snapshot.to_spatial_store()?)
        };
        Self::build_with_dbpf(Some(summary), Some(snapshot), decoded_spatial)
    }

    /// Construct a [`StaticBootstrapDriver`] after reading and validating a
    /// DBPF v2.0 archive file from disk.
    pub fn from_dbpf_file(path: &Path) -> Result<Self, DbpfBootstrapError> {
        let bytes = std::fs::read(path)?;
        Self::from_dbpf_bytes(&bytes)
    }

    fn build_with_dbpf(
        dbpf_summary: Option<DbpfSummary>,
        nhd_snapshot: Option<NhdWorldSnapshot>,
        decoded_spatial: Option<WorldSpatialStore>,
    ) -> Result<Self, DbpfBootstrapError> {
        let mut ids = IdMap::starting_at(2);
        let alice_kernel = ids.map_wire(DEFAULT_ACTOR_ALICE).expect("alice id");
        let bob_kernel = ids.map_wire(DEFAULT_ACTOR_BOB).expect("bob id");
        debug_assert_eq!(alice_kernel, SimId(2));
        debug_assert_eq!(bob_kernel, SimId(3));

        let actors = [(DEFAULT_ACTOR_ALICE, alice_kernel), (DEFAULT_ACTOR_BOB, bob_kernel)];
        let (
            nav,
            simnav_bytes,
            bindings,
            spatial,
            nhd_nav_stats,
            default_lot_id,
            default_spawn,
            lot_targets,
            door_objects,
            sim_poses,
        ) = match (&nhd_snapshot, decoded_spatial) {
            (Some(nhd), Some(spatial)) if !spatial.lots.is_empty() => {
                let projection = project_nhd_to_simnav(
                    nhd,
                    &spatial,
                    STATIC_NAV_EPOCH,
                    1,
                    &actors,
                    &[],
                )?;
                let mut sim_poses = BTreeMap::new();
                for (idx, spawn) in projection.default_actor_poses.iter().enumerate() {
                    let name = if spawn.wire_sim == DEFAULT_ACTOR_ALICE {
                        "Alice".to_owned()
                    } else if spawn.wire_sim == DEFAULT_ACTOR_BOB {
                        "Bob".to_owned()
                    } else {
                        format!("Sim{}", spawn.wire_sim)
                    };
                    let desc_id = nhd
                        .sim_description_ids
                        .get(idx)
                        .copied()
                        .unwrap_or(spawn.wire_sim);
                    sim_poses.insert(
                        spawn.wire_sim,
                        SimPose::new_resident(
                            spawn.wire_sim,
                            desc_id,
                            name,
                            (idx as u64) + 1,
                            spawn.xyz_mm,
                            spawn.identity,
                            idx,
                        ),
                    );
                }
                let default_spawn = projection
                    .default_actor_poses
                    .first()
                    .map_or(([0, 0, 0], (projection.default_lot_id, 0, 0)), |s| {
                        (s.xyz_mm, s.identity)
                    });
                // Always seed an unclaimed visible Sim on the default lot, plus bounded
                // residents across lots so attached clients observe live visible-Sim state.
                let default_desc = nhd
                    .sim_description_ids
                    .get(2)
                    .copied()
                    .unwrap_or(DEFAULT_UNCLAIMED_CHARLIE);
                sim_poses.insert(
                    DEFAULT_UNCLAIMED_CHARLIE,
                    SimPose::new_resident(
                        DEFAULT_UNCLAIMED_CHARLIE,
                        default_desc,
                        "Charlie".to_owned(),
                        3,
                        default_spawn.0,
                        default_spawn.1,
                        2,
                    ),
                );
                let extra_count = nhd
                    .sim_description_ids
                    .len()
                    .saturating_sub(3)
                    .min(MAX_DBPF_SEEDED_UNCLAIMED.saturating_sub(1));
                for extra_idx in 0..extra_count {
                    let wire_sim = DEFAULT_VISIBLE_UNCLAIMED_BASE + extra_idx as u64;
                    let desc_id = nhd.sim_description_ids[3 + extra_idx];
                    let target = if !projection.lot_targets.is_empty() {
                        let lot_idx = (extra_idx + 1) % projection.lot_targets.len();
                        let t = projection.lot_targets[lot_idx];
                        (t.centroid_mm, (t.lot_id, t.room_id, t.level))
                    } else {
                        default_spawn
                    };
                    sim_poses.insert(
                        wire_sim,
                        SimPose::new_resident(
                            wire_sim,
                            desc_id,
                            format!("Resident{}", extra_idx + 1),
                            4 + extra_idx as u64,
                            target.0,
                            target.1,
                            3 + extra_idx,
                        ),
                    );
                }
                (
                    projection.nav,
                    projection.simnav_bytes,
                    projection.bindings,
                    spatial,
                    Some(projection.stats),
                    projection.default_lot_id,
                    default_spawn,
                    projection.lot_targets,
                    projection.door_objects,
                    sim_poses,
                )
            }
            (_, maybe_spatial) => {
                let (nav, simnav_bytes, bindings) = build_static_nav();
                let spatial = maybe_spatial.unwrap_or_else(|| WorldSpatialStore::from_simnav(&nav));
                let mut sim_poses = BTreeMap::new();
                sim_poses.insert(
                    DEFAULT_ACTOR_ALICE,
                    SimPose::new_resident(
                        DEFAULT_ACTOR_ALICE,
                        DEFAULT_ACTOR_ALICE,
                        "Alice".into(),
                        1,
                        [1_000, 0, 1_000],
                        (STATIC_LOT_ID, 0, 0),
                        0,
                    ),
                );
                sim_poses.insert(
                    DEFAULT_ACTOR_BOB,
                    SimPose::new_resident(
                        DEFAULT_ACTOR_BOB,
                        DEFAULT_ACTOR_BOB,
                        "Bob".into(),
                        2,
                        [3_000, 0, 1_000],
                        (STATIC_LOT_ID, 0, 0),
                        1,
                    ),
                );
                sim_poses.insert(
                    DEFAULT_UNCLAIMED_CHARLIE,
                    SimPose::new_resident(
                        DEFAULT_UNCLAIMED_CHARLIE,
                        DEFAULT_UNCLAIMED_CHARLIE,
                        "Charlie".into(),
                        3,
                        [5_000, 0, 1_000],
                        (STATIC_LOT_ID, 1, 0),
                        2,
                    ),
                );
                let door_objects = vec![
                    (DOOR_LIVING_TO_HALLWAY, [4.0, 0.0, 1.0], STATIC_LOT_ID),
                    (DOOR_HALLWAY_TO_STUDY, [8.0, 0.0, 1.0], STATIC_LOT_ID),
                ];
                (
                    nav,
                    simnav_bytes,
                    bindings,
                    spatial,
                    None,
                    STATIC_LOT_ID,
                    ([1_000, 0, 1_000], (STATIC_LOT_ID, 0, 0)),
                    Vec::new(),
                    door_objects,
                    sim_poses,
                )
            }
        };

        let mut world = AuthorityWorld::new();
        world.attach_routing_census();
        world.invalidate_navigation(STATIC_NAV_EPOCH, false);
        world
            .install_navigation(&simnav_bytes, bindings.clone())
            .expect("static bootstrap navmesh must install cleanly");

        Ok(Self {
            world,
            nav,
            simnav_bytes,
            bindings,
            ids,
            players: HashMap::new(),
            sim_poses,
            pending_events: Vec::new(),
            request_connection: None,
            kernel_corr: 0,
            observed_tick: 1,
            snapshot_tick: 1,
            visible_probe_seq: 0,
            walk_mode: WalkExecutionMode::Immediate,
            portal_yields_total: 0,
            external_slot_claims: BTreeMap::new(),
            spatial,
            dbpf_summary,
            nhd_snapshot,
            nhd_nav_stats,
            default_lot_id,
            default_spawn,
            lot_targets,
            door_objects,
        })
    }

    /// Validated DBPF archive summary when booted with `--world-dbpf`.
    #[must_use]
    pub fn dbpf_summary(&self) -> Option<&DbpfSummary> {
        self.dbpf_summary.as_ref()
    }

    /// Decoded `.nhd` world snapshot when booted with `--world-dbpf`.
    #[must_use]
    pub fn nhd_snapshot(&self) -> Option<&NhdWorldSnapshot> {
        self.nhd_snapshot.as_ref()
    }

    /// Cleanroom `IWorld` spatial store backing this driver.
    #[must_use]
    pub fn spatial(&self) -> &WorldSpatialStore {
        &self.spatial
    }

    /// Installed `SIMNAV01` navigation mesh backing this driver.
    #[must_use]
    pub fn nav(&self) -> &SimNav {
        &self.nav
    }

    /// Installed `live_navigation::Bindings` backing this driver.
    #[must_use]
    pub fn nav_bindings(&self) -> &Bindings {
        &self.bindings
    }

    /// Multi-lot NHD->SIMNAV projection metrics when booted with an `.nhd` world containing lots.
    #[must_use]
    pub fn nhd_nav_stats(&self) -> Option<NhdNavStats> {
        self.nhd_nav_stats
    }

    /// Representative entry targets per projected DBPF lot.
    #[must_use]
    pub fn lot_targets(&self) -> &[LotNavTarget] {
        &self.lot_targets
    }

    /// Content hash of the installed `SIMNAV01` navmesh.
    #[must_use]
    pub fn simnav_content_hash(&self) -> u64 {
        self.nav.header.content_hash
    }

    /// Plan a deterministic A*/SIMNAV route between two cell IDs on the active snapshot.
    pub fn plan_route_cells(
        &self,
        sim_id: SimId,
        start_cell: u32,
        goal_cell: u32,
        flags: u32,
    ) -> Result<RoutePlan, KernelError> {
        let snapshot = self
            .world
            .current_navigation()
            .map_err(|_| KernelError::NavFormatUnsupported)?;
        snapshot.plan(sim_id, start_cell, goal_cell, flags)
    }

    /// Deterministic operator summary of DBPF validation + `IWorld` spatial state.
    #[must_use]
    pub fn dbpf_world_summary_line(&self) -> String {
        let spatial_hash = self.spatial.fingerprint();
        match (&self.dbpf_summary, &self.nhd_snapshot, self.nhd_nav_stats) {
            (Some(summary), Some(nhd), Some(nav_stats)) => format!(
                "world-dbpf validated version={}.{} entries={} compressed={} raw={} types={} compressed_bytes={} uncompressed_bytes={} index_fingerprint={:016x} nhd_lots={} nhd_rooms={} nhd_sims={} nhd_layers={} nhd_script_objects={} nhd_fingerprint={:016x} lots={} doors={} spatial_hash={:016x} nav_cells={} nav_portals={} nav_cross_lot={} nav_doors={} simnav_hash={:016x}",
                summary.major_version,
                summary.minor_version,
                summary.entry_count,
                summary.compressed_count,
                summary.raw_count,
                summary.type_counts.len(),
                summary.total_compressed_bytes,
                summary.total_uncompressed_bytes,
                summary.index_fingerprint,
                nhd.lots.len(),
                nhd.total_room_count(),
                nhd.sim_description_ids.len(),
                nhd.layers.len(),
                nhd.script_object_count,
                nhd.fingerprint,
                self.spatial.lots.len(),
                self.spatial.doors.len(),
                spatial_hash,
                nav_stats.cell_count,
                nav_stats.portal_count,
                nav_stats.cross_lot_portal_count,
                nav_stats.door_portal_count,
                self.nav.header.content_hash,
            ),
            (Some(summary), Some(nhd), None) => format!(
                "world-dbpf validated version={}.{} entries={} compressed={} raw={} types={} compressed_bytes={} uncompressed_bytes={} index_fingerprint={:016x} nhd_lots={} nhd_rooms={} nhd_sims={} nhd_layers={} nhd_script_objects={} nhd_fingerprint={:016x} lots={} doors={} spatial_hash={:016x}",
                summary.major_version,
                summary.minor_version,
                summary.entry_count,
                summary.compressed_count,
                summary.raw_count,
                summary.type_counts.len(),
                summary.total_compressed_bytes,
                summary.total_uncompressed_bytes,
                summary.index_fingerprint,
                nhd.lots.len(),
                nhd.total_room_count(),
                nhd.sim_description_ids.len(),
                nhd.layers.len(),
                nhd.script_object_count,
                nhd.fingerprint,
                self.spatial.lots.len(),
                self.spatial.doors.len(),
                spatial_hash,
            ),
            (Some(summary), None, _) => format!(
                "world-dbpf validated version={}.{} entries={} compressed={} raw={} types={} compressed_bytes={} uncompressed_bytes={} index_fingerprint={:016x} lots={} doors={} spatial_hash={:016x}",
                summary.major_version,
                summary.minor_version,
                summary.entry_count,
                summary.compressed_count,
                summary.raw_count,
                summary.type_counts.len(),
                summary.total_compressed_bytes,
                summary.total_uncompressed_bytes,
                summary.index_fingerprint,
                self.spatial.lots.len(),
                self.spatial.doors.len(),
                spatial_hash,
            ),
            (None, _, _) => format!(
                "world-dbpf none lots={} doors={} spatial_hash={:016x}",
                self.spatial.lots.len(),
                self.spatial.doors.len(),
                spatial_hash,
            ),
        }
    }

    /// Current authoritative position in millimetres for a tracked Sim.
    #[must_use]
    pub fn sim_position_mm(&self, wire_sim: u64) -> Option<[i32; 3]> {
        self.sim_poses.get(&wire_sim).map(|pose| pose.xyz_mm)
    }

    /// Number of walks currently in flight inside [`WalkCoordinator`].
    #[must_use]
    pub fn active_walk_count(&self) -> usize {
        self.world.walk_coordinator.active_count()
    }

    /// Current holder of `(object, slot)` in the authoritative slot reservation table.
    #[must_use]
    pub fn portal_slot_holder(&self, object: u64, slot: u32) -> Option<u64> {
        self.world
            .slots
            .holder(ObjectGuid(object), SlotIndex(slot))
            .map(|sim| self.ids.kernel_to_wire(sim).unwrap_or(u64::from(sim.0)))
    }

    fn player(&mut self, public: i32) -> Result<PlayerId, RefusalCode> {
        if let Some(player) = self.players.get(&public) {
            return Ok(*player);
        }
        let next = u32::try_from(self.players.len())
            .ok()
            .and_then(|n| n.checked_add(1))
            .ok_or(RefusalCode::IdSpaceFull)?;
        let player = PlayerId(next);
        self.players.insert(public, player);
        Ok(player)
    }

    fn wire_to_existing_kernel(&self, wire_sim: u64) -> Option<SimId> {
        self.bindings
            .actors
            .iter()
            .find_map(|(wire, kernel)| (*wire == wire_sim).then_some(*kernel))
    }

    fn ensure_actor_bound(&mut self, wire_sim: u64) -> Result<SimId, RefusalCode> {
        if wire_sim == 0 {
            return Err(RefusalCode::BadLine);
        }
        let kernel_sim = self.ids.map_wire(wire_sim)?;
        if !self.bindings.actors.iter().any(|(w, _)| *w == wire_sim) {
            self.bindings.generation = self
                .bindings
                .generation
                .checked_add(1)
                .ok_or(RefusalCode::IdSpaceFull)?;
            self.bindings.actors.push((wire_sim, kernel_sim));
            self.world
                .install_navigation(&self.simnav_bytes, self.bindings.clone())
                .map_err(|_| RefusalCode::BadLine)?;
        }
        let (spawn_xyz, spawn_identity) = self.default_spawn;
        self.sim_poses
            .entry(wire_sim)
            .or_insert_with(|| SimPose::from_spawn(wire_sim, spawn_xyz, spawn_identity));
        Ok(kernel_sim)
    }

    fn emit(&mut self, corr: u64, kind: &str, fields: Vec<String>, requester: Option<crate::ConnId>) {
        self.pending_events.push(RoutedEvent {
            event: m::Event {
                seq: 0,
                tick: self.observed_tick,
                corr,
                kind: kind.into(),
                fields,
            },
            owner: None,
            requester,
        });
    }

    fn snapshot_sims(&self) -> Vec<SnapshotSim> {
        self.sim_poses
            .iter()
            .map(|(&wire_sim, pose)| SnapshotSim {
                object_id: wire_sim,
                name: pose.name.clone(),
                household_id: pose.household_id,
                position: pose.position_m(),
                interaction_id: None,
                owning_player_id: self.owner(wire_sim),
                interaction_key: None,
                lot_id: Some(pose.identity.0),
                queue_count: Some(0),
                posture_container: Some(pose.posture_container),
                posture_type: Some(pose.posture_type.clone()),
                description_id: Some(pose.description_id),
            })
            .collect()
    }

    fn snapshot_model(&self) -> WorldSnapshot {
        let sims = self.snapshot_sims();
        let objects = self
            .door_objects
            .iter()
            .map(|&(object_id, position, lot_id)| SnapshotObject {
                object_id,
                script_class: "Sims3.Gameplay.Objects.Door.DoorSingle".into(),
                position,
                lot_id: Some(lot_id),
            })
            .collect();
        WorldSnapshot {
            tick: self.snapshot_tick,
            world_name: STATIC_WORLD_NAME.into(),
            save_name: STATIC_SAVE_NAME.into(),
            speed: "Normal".into(),
            sims,
            objects,
        }
    }

    fn walk_step_budget(&self) -> usize {
        self.nav.cells.len().saturating_mul(4).max(256)
    }

    /// Bounded summary of unclaimed visible-Sim posture telemetry on this driver.
    #[must_use]
    pub fn unclaimed_posture_summary_line(&self) -> String {
        let sims = self.snapshot_sims();
        crate::visible_state::summarize_unclaimed_postures(&sims, &self.claimed_sims()).summary_line()
    }

    fn cell_target(&self, cell_id: u32) -> Option<([i32; 3], (u64, u64, i16))> {
        let cell = self.nav.cells.get(cell_id as usize)?;
        let binding = self.bindings.cells.get(cell_id as usize)?;
        let xyz_mm = [
            cell.centroid_cm[0].checked_mul(10)?,
            cell.centroid_cm[1].checked_mul(10)?,
            cell.centroid_cm[2].checked_mul(10)?,
        ];
        Some((xyz_mm, (binding.lot_id, binding.room_id, binding.level)))
    }

    fn resolve_goal_identity(&self, goal_xyz_mm: [i32; 3]) -> Result<(u64, u64, i16), RefusalCode> {
        let point_cm = Snapshot::quantize_mm(goal_xyz_mm);
        let snapshot = self
            .world
            .current_navigation()
            .map_err(|_| RefusalCode::RouteFailed)?;
        for b in &self.bindings.cells {
            if snapshot
                .map_cm(point_cm, b.lot_id, b.room_id, b.level, false)
                .is_ok()
            {
                return Ok((b.lot_id, b.room_id, b.level));
            }
        }
        Err(RefusalCode::RouteFailed)
    }

    fn sim_label(&self, sim: SimId) -> String {
        self.ids
            .kernel_to_wire(sim)
            .map_or_else(|| sim.0.to_string(), |w| w.to_string())
    }

    fn cell_identity(&self, cell_id: u32) -> (u64, u64, i16) {
        self.bindings
            .cells
            .get(cell_id as usize)
            .map_or(self.default_spawn.1, |b| (b.lot_id, b.room_id, b.level))
    }

    fn apply_walk_events(&mut self, corr: u64, events: &[WalkStepEvent], emit_progress: bool) {
        for ev in events {
            match ev {
                WalkStepEvent::PortalReserved { sim, door_guid, slots, generation, tick } => {
                    self.observed_tick = self.observed_tick.max(*tick);
                    if emit_progress {
                        let slot_csv = slots
                            .iter()
                            .map(|s| s.0.to_string())
                            .collect::<Vec<_>>()
                            .join(",");
                        self.emit(
                            corr,
                            "PortalReserved",
                            vec![
                                self.sim_label(*sim),
                                door_guid.to_string(),
                                slot_csv,
                                generation.to_string(),
                            ],
                            None,
                        );
                    }
                }
                WalkStepEvent::PortalReleased { sim, door_guid, slots, tick } => {
                    self.observed_tick = self.observed_tick.max(*tick);
                    if emit_progress {
                        let slot_csv = slots
                            .iter()
                            .map(|s| s.0.to_string())
                            .collect::<Vec<_>>()
                            .join(",");
                        self.emit(
                            corr,
                            "PortalReleased",
                            vec![self.sim_label(*sim), door_guid.to_string(), slot_csv],
                            None,
                        );
                    }
                }
                WalkStepEvent::WalkYielded { sim, blocker, door_guid, slot, leg_index, tick } => {
                    self.observed_tick = self.observed_tick.max(*tick);
                    self.portal_yields_total += 1;
                    self.emit(
                        corr,
                        "WalkYielded",
                        vec![
                            self.sim_label(*sim),
                            self.sim_label(*blocker),
                            door_guid.to_string(),
                            slot.0.to_string(),
                            leg_index.to_string(),
                        ],
                        None,
                    );
                }
                WalkStepEvent::WalkLegAdvanced { sim, corr: ev_corr, leg_index, cell_id, xyz_mm, tick, .. } => {
                    self.observed_tick = self.observed_tick.max(*tick);
                    let identity = self.cell_identity(*cell_id);
                    if let Some(wire_sim) = self.ids.kernel_to_wire(*sim) {
                        if let Some(pose) = self.sim_poses.get_mut(&wire_sim) {
                            pose.xyz_mm = *xyz_mm;
                            pose.identity = identity;
                            pose.posture_type = DEFAULT_POSTURE_WALKING.into();
                        }
                        self.snapshot_tick = self.snapshot_tick.saturating_add(1);
                        if emit_progress {
                            self.emit(
                                *ev_corr,
                                "SimPoseUpdated",
                                vec![
                                    wire_sim.to_string(),
                                    xyz_mm[0].to_string(),
                                    xyz_mm[1].to_string(),
                                    xyz_mm[2].to_string(),
                                    identity.0.to_string(),
                                    identity.1.to_string(),
                                    identity.2.to_string(),
                                    leg_index.to_string(),
                                ],
                                None,
                            );
                        }
                    }
                }
                WalkStepEvent::WalkCompleted { sim, corr: ev_corr, goal_cell, xyz_mm, tick, yields } => {
                    self.observed_tick = self.observed_tick.max(*tick);
                    self.world.plans_served += 1;
                    let identity = self.cell_identity(*goal_cell);
                    if let Some(wire_sim) = self.ids.kernel_to_wire(*sim) {
                        if let Some(pose) = self.sim_poses.get_mut(&wire_sim) {
                            pose.xyz_mm = *xyz_mm;
                            pose.identity = identity;
                            pose.posture_type = DEFAULT_POSTURE_STANDING.into();
                        }
                        self.snapshot_tick = self.snapshot_tick.saturating_add(1);
                        if emit_progress {
                            self.emit(
                                *ev_corr,
                                "WalkCompleted",
                                vec![
                                    wire_sim.to_string(),
                                    goal_cell.to_string(),
                                    xyz_mm[0].to_string(),
                                    xyz_mm[1].to_string(),
                                    xyz_mm[2].to_string(),
                                    yields.to_string(),
                                ],
                                None,
                            );
                        }
                    }
                }
                WalkStepEvent::WalkCancelled { sim, corr: ev_corr, tick } => {
                    self.observed_tick = self.observed_tick.max(*tick);
                    if let Some(wire_sim) = self.ids.kernel_to_wire(*sim) {
                        if let Some(pose) = self.sim_poses.get_mut(&wire_sim) {
                            pose.posture_type = DEFAULT_POSTURE_STANDING.into();
                        }
                        self.snapshot_tick = self.snapshot_tick.saturating_add(1);
                    }
                    if emit_progress {
                        self.emit(
                            *ev_corr,
                            "WalkCancelled",
                            vec![self.sim_label(*sim)],
                            None,
                        );
                    }
                }
            }
        }
    }

    fn release_sim(&mut self, kernel_sim: SimId, corr: u64, requester: Option<crate::ConnId>) {
        if let Some(events) = self.world.cancel_coordinated_walk(kernel_sim) {
            let emit_progress = self.walk_mode != WalkExecutionMode::Immediate;
            self.apply_walk_events(corr, &events, emit_progress);
        }
        let held_keys: Vec<_> = self
            .external_slot_claims
            .iter()
            .filter_map(|(key, res)| (res.sim == kernel_sim).then_some(*key))
            .collect();
        for key in held_keys {
            if let Some(res) = self.external_slot_claims.remove(&key) {
                let _ = self.world.slots.release(res);
            }
        }
        let wire_and_owner = self
            .ids
            .kernel_to_wire(kernel_sim)
            .and_then(|wire| self.owner(wire).map(|player| (wire, player)));
        self.world.authority.owners.remove(&kernel_sim);
        self.world.private_navigation.claim_changed(kernel_sim);
        self.world.authority.claimed_sims.remove(&kernel_sim);
        self.world.aspirations.claim_remove(kernel_sim);
        self.world.authority.active_households.retain(|hh| {
            self.world
                .authority
                .members
                .get(hh)
                .is_some_and(|members| {
                    members
                        .iter()
                        .any(|s| self.world.authority.claimed_sims.contains(s))
                })
        });
        if let Some((wire, player)) = wire_and_owner {
            self.snapshot_tick = self.snapshot_tick.saturating_add(1);
            self.emit(corr, "SimReleased", vec![player.to_string(), wire.to_string()], requester);
            self.emit(corr, "SimAutonomyChanged", vec![wire.to_string(), "0".into()], requester);
        }
    }

    fn release_player_claims(&mut self, public: i32, corr: u64, requester: Option<crate::ConnId>) {
        if let Some(player) = self.players.get(&public).copied() {
            self.world.client_roles.remove(&player.0);
            let sims: Vec<_> = self
                .world
                .authority
                .owners
                .iter()
                .filter(|(_, owner)| **owner == player)
                .map(|(sim, _)| *sim)
                .collect();
            for sim in sims {
                self.release_sim(sim, corr, requester);
            }
            self.world.private_navigation.disconnected(player);
        }
    }

    fn handle_join_session(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [name_hex, screen] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        m::hex_decode(name_hex).map_err(|_| RefusalCode::BadLine)?;
        if screen != m::NULL_FIELD {
            m::hex_decode(screen).map_err(|_| RefusalCode::BadLine)?;
        }
        self.player(cmd.player_id)?;
        self.release_player_claims(cmd.player_id, 0, None);
        self.emit(
            cmd.corr,
            "SessionJoined",
            vec![
                cmd.player_id.to_string(),
                name_hex.clone(),
                "~".into(),
                m::enc_list(&[m::hex_encode("presentation_stream")]),
            ],
            None,
        );
        self.emit(cmd.corr, "GameSpeedChanged", vec!["Normal".into()], None);
        if let Some(conn) = self.request_connection {
            self.emit(
                cmd.corr,
                "FullSnapshot",
                vec![self.snapshot_model().wire_body()],
                Some(conn),
            );
            self.emit(
                cmd.corr,
                "LotLocalAuthorityModeChanged",
                vec![cmd.player_id.to_string(), "FullPuppetFallback".into()],
                Some(conn),
            );
        }
        encode_ack(cmd.corr, &cmd.verb, Vec::new())
    }

    fn handle_request_world(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        if !cmd.args.is_empty() {
            return Err(RefusalCode::BadLine);
        }
        let mut meta = format!(
            "mode=static-bootstrap;lot={};rooms={};cells={};portals={}",
            self.default_lot_id,
            self.nav.rooms.len(),
            self.nav.cells.len(),
            self.nav.portals.len()
        );
        if let Some(summary) = &self.dbpf_summary {
            meta.push_str(&format!(
                ";dbpf_entries={};dbpf_compressed={};dbpf_raw={};spatial_hash={:016x}",
                summary.entry_count,
                summary.compressed_count,
                summary.raw_count,
                self.spatial.fingerprint(),
            ));
        }
        if let Some(nhd) = &self.nhd_snapshot {
            meta.push_str(&format!(
                ";nhd_lots={};nhd_rooms={};nhd_sims={};nhd_script_objects={};nhd_fingerprint={:016x}",
                nhd.lots.len(),
                nhd.total_room_count(),
                nhd.sim_description_ids.len(),
                nhd.script_object_count,
                nhd.fingerprint,
            ));
        }
        if let Some(nav_stats) = self.nhd_nav_stats {
            meta.push_str(&format!(
                ";nhd_nav_lots={};nhd_nav_rooms={};nhd_nav_cells={};nhd_nav_portals={};nhd_nav_cross_lot={};nhd_nav_doors={};simnav_hash={:016x}",
                nav_stats.lot_count,
                nav_stats.room_count,
                nav_stats.cell_count,
                nav_stats.portal_count,
                nav_stats.cross_lot_portal_count,
                nav_stats.door_portal_count,
                self.nav.header.content_hash,
            ));
            if !self.lot_targets.is_empty() {
                let targets: Vec<String> = self
                    .lot_targets
                    .iter()
                    .take(256)
                    .map(|t| {
                        format!(
                            "{}@{}:{},{},{},{},{}",
                            t.lot_id,
                            t.entry_cell_id,
                            t.centroid_mm[0],
                            t.centroid_mm[1],
                            t.centroid_mm[2],
                            t.room_id,
                            t.level
                        )
                    })
                    .collect();
                meta.push_str(&format!(";nav_targets={}", targets.join("|")));
            }
        }
        meta.push('\n');
        let world = WorldSave {
            save_name: STATIC_SAVE_NAME.into(),
            files: vec![WorldSaveFile {
                name: "bootstrap.meta".into(),
                data: meta.into_bytes(),
            }],
        };
        if let Some(conn) = self.request_connection {
            let folder = m::hex_encode(&world.folder_name());
            let total = world.files.len().to_string();
            for (index, file) in world.files.iter().enumerate() {
                self.emit(
                    cmd.corr,
                    "WorldFile",
                    vec![
                        folder.clone(),
                        index.to_string(),
                        total.clone(),
                        m::hex_encode(&file.name),
                        file.data.len().to_string(),
                        w::b64_encode(&file.data),
                    ],
                    Some(conn),
                );
            }
        }
        encode_ack(cmd.corr, &cmd.verb, Vec::new())
    }

    fn handle_claim_sim(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [sim_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let wire_sim: u64 = parse_field(sim_s)?;
        let player = self.player(cmd.player_id)?;
        let prior_owner = self
            .wire_to_existing_kernel(wire_sim)
            .and_then(|k| self.world.authority.owners.get(&k).copied());
        if let Some(existing_owner) = prior_owner {
            if existing_owner != player {
                return Err(RefusalCode::UnauthorizedClientInsertion);
            }
        }
        let kernel_sim = self.ensure_actor_bound(wire_sim)?;
        self.kernel_corr = self
            .kernel_corr
            .checked_add(1)
            .ok_or(RefusalCode::BadLine)?;
        let line = format!(
            "CMD|{}|ClaimSim|{}|{}",
            self.kernel_corr, kernel_sim.0, kernel_sim.0
        );
        let mut replies = Vec::new();
        self.world
            .handle_line(player, RoleTag::Client, &line, &mut replies);
        if let Some(code) = first_kernel_refusal(&replies) {
            return Err(code);
        }
        if prior_owner.is_none() {
            self.snapshot_tick = self.snapshot_tick.saturating_add(1);
            self.emit(
                cmd.corr,
                "SimClaimed",
                vec![
                    cmd.player_id.to_string(),
                    wire_sim.to_string(),
                    self.default_lot_id.to_string(),
                ],
                None,
            );
            self.emit(
                cmd.corr,
                "SimAutonomyChanged",
                vec![wire_sim.to_string(), "1".into()],
                None,
            );
        }
        encode_ack(cmd.corr, &cmd.verb, vec![wire_sim.to_string()])
    }

    fn handle_release_sim(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [sim_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let wire_sim: u64 = parse_field(sim_s)?;
        let player = self.player(cmd.player_id)?;
        let Some(kernel_sim) = self.wire_to_existing_kernel(wire_sim) else {
            return Err(RefusalCode::UnauthorizedClientInsertion);
        };
        if self.world.authority.owners.get(&kernel_sim) != Some(&player) {
            return Err(RefusalCode::UnauthorizedClientInsertion);
        }
        self.release_sim(kernel_sim, cmd.corr, self.request_connection);
        encode_ack(cmd.corr, &cmd.verb, Vec::new())
    }

    fn handle_set_client_role(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [role_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let kernel_role = match role_s.as_str() {
            "Server" => "player",
            "Client" => "presenter",
            _ => return Err(RefusalCode::BadLine),
        };
        let player = self.player(cmd.player_id)?;
        self.kernel_corr = self
            .kernel_corr
            .checked_add(1)
            .ok_or(RefusalCode::BadLine)?;
        let line = format!("CMD|{}|SetClientRole|{kernel_role}", self.kernel_corr);
        let mut replies = Vec::new();
        self.world
            .handle_line(player, RoleTag::Client, &line, &mut replies);
        if let Some(code) = first_kernel_refusal(&replies) {
            return Err(code);
        }
        encode_ack(cmd.corr, &cmd.verb, Vec::new())
    }

    fn handle_navigate_astar(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let wire_sim: u64 = match cmd.args.first() {
            Some(s) => parse_field(s)?,
            None => return Err(RefusalCode::BadLine),
        };
        let player = self.player(cmd.player_id)?;
        let Some(kernel_sim) = self.wire_to_existing_kernel(wire_sim) else {
            return Err(RefusalCode::UnauthorizedClientInsertion);
        };
        if self.world.authority.owners.get(&kernel_sim) != Some(&player) {
            return Err(RefusalCode::UnauthorizedClientInsertion);
        }
        let current_pose = self
            .sim_poses
            .get(&wire_sim)
            .cloned()
            .ok_or(RefusalCode::SimNotFound)?;

        let (start_xyz_mm, start_identity, goal_xyz_mm, goal_identity, flags) =
            match cmd.args.as_slice() {
                // Goal cell only: start from the Sim's current authoritative position.
                [_, goal_cell_s, flags_s] => {
                    let goal_cell: u32 = parse_field(goal_cell_s)?;
                    let flags: u32 = parse_field(flags_s)?;
                    let Some((goal_xyz_mm, goal_identity)) = self.cell_target(goal_cell) else {
                        return Ok(refusal_with_text(cmd, RefusalCode::RouteFailed, "unknown goal cell"));
                    };
                    (current_pose.xyz_mm, current_pose.identity, goal_xyz_mm, goal_identity, flags)
                }
                // Explicit start cell (or "~" for current position) + goal cell.
                [_, start_cell_s, goal_cell_s, flags_s] => {
                    let goal_cell: u32 = parse_field(goal_cell_s)?;
                    let flags: u32 = parse_field(flags_s)?;
                    let (start_xyz_mm, start_identity) = if start_cell_s == m::NULL_FIELD {
                        (current_pose.xyz_mm, current_pose.identity)
                    } else {
                        let start_cell: u32 = parse_field(start_cell_s)?;
                        let Some(target) = self.cell_target(start_cell) else {
                            return Ok(refusal_with_text(cmd, RefusalCode::RouteFailed, "unknown start cell"));
                        };
                        target
                    };
                    let Some((goal_xyz_mm, goal_identity)) = self.cell_target(goal_cell) else {
                        return Ok(refusal_with_text(cmd, RefusalCode::RouteFailed, "unknown goal cell"));
                    };
                    (start_xyz_mm, start_identity, goal_xyz_mm, goal_identity, flags)
                }
                // Goal XYZ in mm: start from the Sim's current authoritative position.
                [_, gx_s, gy_s, gz_s, flags_s] => {
                    let goal_xyz_mm = [parse_field(gx_s)?, parse_field(gy_s)?, parse_field(gz_s)?];
                    let flags: u32 = parse_field(flags_s)?;
                    let Ok(goal_identity) = self.resolve_goal_identity(goal_xyz_mm) else {
                        return Ok(refusal_with_text(cmd, RefusalCode::RouteFailed, "goal out of bounds"));
                    };
                    (current_pose.xyz_mm, current_pose.identity, goal_xyz_mm, goal_identity, flags)
                }
                // Goal XYZ in mm + explicit (lot, room, level): start from current authoritative position.
                [_, gx_s, gy_s, gz_s, lot_s, room_s, level_s, flags_s] => {
                    let goal_xyz_mm = [parse_field(gx_s)?, parse_field(gy_s)?, parse_field(gz_s)?];
                    let goal_identity = (parse_field(lot_s)?, parse_field(room_s)?, parse_field(level_s)?);
                    let flags: u32 = parse_field(flags_s)?;
                    (current_pose.xyz_mm, current_pose.identity, goal_xyz_mm, goal_identity, flags)
                }
                _ => return Err(RefusalCode::BadLine),
            };

        if flags & !FLAG_ALLOW_WATER != 0 {
            return Ok(refusal_with_text(cmd, RefusalCode::RouteFailed, "unsupported navigation flags"));
        }

        let request = NavRequest {
            epoch: self.bindings.epoch,
            generation: self.bindings.generation,
            corr: cmd.corr,
            actor_sim_id: wire_sim,
            kernel_sim,
            start_xyz_mm,
            goal_xyz_mm,
            start_identity,
            goal_identity,
            flags,
        };
        self.world.navigate_requests += 1;
        let (pinned, start_events) = match self
            .world
            .start_coordinated_walk(request, current_pose.xyz_mm)
        {
            Ok(result) => result,
            Err(error) => {
                return Ok(refusal_with_text(
                    cmd,
                    RefusalCode::RouteFailed,
                    &nav_error_text(error),
                ));
            }
        };

        let boundary = pinned.snapshot().graph().boundary_legs(pinned.plan());
        let legs = u32::try_from(boundary.len()).unwrap_or(u32::MAX);
        let hash = NavGraph::plan_hash(pinned.plan());
        let cost_mm = pinned.plan().total_cost_mm;
        let goal_cell = pinned.plan().goal_cell;
        let mut frames = Vec::with_capacity(boundary.len() + 1);
        frames.push(format!(
            "Rt|{}|{}|{}|{:016x}|{}",
            cmd.corr, wire_sim, legs, hash, cost_mm
        ));
        for (leg_index, leg) in (0u32..).zip(&boundary) {
            let [x, y, z] = leg.to_cm;
            frames.push(format!(
                "Vp|rt|{}|{}|{}|{}|{}|{}|{}",
                cmd.corr, wire_sim, leg_index, leg.path_type, x, y, z
            ));
        }

        self.world
            .routes
            .insert(kernel_sim.0, (goal_cell, legs, cost_mm, hash));

        for batch in frames.chunks(crate::presentation::MAX_LINES) {
            let encoded: Vec<_> = batch
                .iter()
                .map(|line| m::hex_encode(&format!("0|{line}")))
                .collect();
            self.emit(cmd.corr, "SimAnimation", vec![m::enc_list(&encoded)], None);
        }

        let emit_progress = self.walk_mode != WalkExecutionMode::Immediate;
        if let Some(pose) = self.sim_poses.get_mut(&wire_sim) {
            pose.posture_type = DEFAULT_POSTURE_WALKING.into();
        }
        self.snapshot_tick = self.snapshot_tick.saturating_add(1);
        self.apply_walk_events(cmd.corr, &start_events, emit_progress);
        if self.walk_mode == WalkExecutionMode::Immediate {
            let budget = self.walk_step_budget();
            let step_events = self.world.step_coordinated_walks_until_idle(budget);
            let blocked = step_events
                .iter()
                .any(|ev| matches!(ev, WalkStepEvent::WalkYielded { .. }));
            self.apply_walk_events(cmd.corr, &step_events, blocked);
        } else {
            self.observed_tick = self.observed_tick.max(self.world.clock.native_tick_cnt);
        }

        encode_ack(
            cmd.corr,
            &cmd.verb,
            vec![
                format!("legs={legs}"),
                format!("cost_mm={cost_mm}"),
                format!("hash={hash:016x}"),
                format!("tick={}", self.observed_tick),
            ],
        )
    }

    fn handle_set_walk_mode(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [mode_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let mode = match mode_s.as_str() {
            "Immediate" => WalkExecutionMode::Immediate,
            "Stepped" => WalkExecutionMode::Stepped,
            "ManualStep" => WalkExecutionMode::ManualStep,
            _ => return Err(RefusalCode::BadLine),
        };
        self.walk_mode = mode;
        if mode == WalkExecutionMode::Immediate && !self.world.walk_coordinator.is_empty() {
            let budget = self.walk_step_budget();
            let events = self.world.step_coordinated_walks_until_idle(budget);
            self.apply_walk_events(cmd.corr, &events, true);
        }
        encode_ack(cmd.corr, &cmd.verb, vec![mode_s.clone()])
    }

    fn handle_advance_walk_ticks(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [count_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let count: usize = parse_field(count_s)?;
        if count == 0 || count > 1024 {
            return Err(RefusalCode::BadLine);
        }
        for _ in 0..count {
            let events = self.world.step_coordinated_walks();
            self.apply_walk_events(cmd.corr, &events, true);
        }
        encode_ack(
            cmd.corr,
            &cmd.verb,
            vec![
                format!("ticks={count}"),
                format!("active={}", self.world.walk_coordinator.active_count()),
                format!("yields={}", self.portal_yields_total),
            ],
        )
    }

    fn handle_route_slot_claim(&mut self, cmd: &Command, release: bool) -> Result<Vec<u8>, RefusalCode> {
        let [sim_s, obj_s, slot_s, gen_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let wire_sim: u64 = parse_field(sim_s)?;
        let object_id: u64 = parse_field(obj_s)?;
        let slot_id: u32 = parse_field(slot_s)?;
        let generation: u32 = parse_field(gen_s)?;
        let player = self.player(cmd.player_id)?;
        let Some(kernel_sim) = self.wire_to_existing_kernel(wire_sim) else {
            return Err(RefusalCode::UnauthorizedClientInsertion);
        };
        if self.world.authority.owners.get(&kernel_sim) != Some(&player) {
            return Err(RefusalCode::UnauthorizedClientInsertion);
        }
        let reservation = SlotReservation {
            sim: kernel_sim,
            object: ObjectGuid(object_id),
            slot: SlotIndex(slot_id),
            policy: LockingPolicy::MustNotHaveKey,
            generation,
        };
        if release {
            if self.world.slots.release(reservation).is_none() {
                return Ok(refusal_with_text(
                    cmd,
                    RefusalCode::SlotAlreadyReserved,
                    "slot not held by sim/generation",
                ));
            }
            self.external_slot_claims.remove(&(object_id, slot_id));
            if self.walk_mode == WalkExecutionMode::Immediate && !self.world.walk_coordinator.is_empty() {
                let budget = self.walk_step_budget();
                let events = self.world.step_coordinated_walks_until_idle(budget);
                self.apply_walk_events(cmd.corr, &events, true);
            }
            return encode_ack(
                cmd.corr,
                &cmd.verb,
                vec![
                    wire_sim.to_string(),
                    object_id.to_string(),
                    slot_id.to_string(),
                    format!("tick={}", self.observed_tick),
                ],
            );
        }
        match self.world.slots.reserve(reservation) {
            Ok(()) => {
                self.external_slot_claims
                    .insert((object_id, slot_id), reservation);
                encode_ack(
                    cmd.corr,
                    &cmd.verb,
                    vec![
                        wire_sim.to_string(),
                        object_id.to_string(),
                        slot_id.to_string(),
                        format!("tick={}", self.observed_tick),
                    ],
                )
            }
            Err(holder) => Ok(refusal_with_text(
                cmd,
                RefusalCode::SlotAlreadyReserved,
                &self.sim_label(holder),
            )),
        }
    }

    fn handle_query_sim_pose(&self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        let [sim_s] = cmd.args.as_slice() else {
            return Err(RefusalCode::BadLine);
        };
        let wire_sim: u64 = parse_field(sim_s)?;
        let pose = self
            .sim_poses
            .get(&wire_sim)
            .ok_or(RefusalCode::SimNotFound)?;
        let active = self
            .wire_to_existing_kernel(wire_sim)
            .is_some_and(|k| self.world.walk_coordinator.active_walk(k).is_some());
        encode_ack(
            cmd.corr,
            &cmd.verb,
            vec![
                wire_sim.to_string(),
                pose.xyz_mm[0].to_string(),
                pose.xyz_mm[1].to_string(),
                pose.xyz_mm[2].to_string(),
                pose.identity.0.to_string(),
                pose.identity.1.to_string(),
                pose.identity.2.to_string(),
                format!("active={}", u8::from(active)),
            ],
        )
    }

    fn dispatch(&mut self, cmd: &Command) -> Result<Vec<u8>, RefusalCode> {
        match cmd.verb.as_str() {
            "JoinSession" => self.handle_join_session(cmd),
            "LeaveSession" => {
                if !cmd.args.is_empty() {
                    return Err(RefusalCode::BadLine);
                }
                self.release_player_claims(cmd.player_id, cmd.corr, self.request_connection);
                encode_ack(cmd.corr, &cmd.verb, Vec::new())
            }
            "RequestWorld" => self.handle_request_world(cmd),
            "ClaimSim" => self.handle_claim_sim(cmd),
            "ReleaseSim" => self.handle_release_sim(cmd),
            "SetClientRole" => self.handle_set_client_role(cmd),
            "AckSnapshot" => {
                let [tick_s] = cmd.args.as_slice() else {
                    return Err(RefusalCode::BadLine);
                };
                let _: i64 = parse_field(tick_s)?;
                encode_ack(cmd.corr, &cmd.verb, Vec::new())
            }
            "NavigateAStar" => self.handle_navigate_astar(cmd),
            "SetWalkExecutionMode" => self.handle_set_walk_mode(cmd),
            "AdvanceWalkTicks" => self.handle_advance_walk_ticks(cmd),
            "RouteSlotClaim" => self.handle_route_slot_claim(cmd, false),
            "RouteSlotRelease" => self.handle_route_slot_claim(cmd, true),
            "QuerySimPose" => self.handle_query_sim_pose(cmd),
            verb if crate::bridge_driver::PUBLIC_VERBS
                .iter()
                .any(|(known, _)| *known == verb) =>
            {
                Err(RefusalCode::StaticBootstrapUnsupported)
            }
            _ => Err(RefusalCode::BadLine),
        }
    }
}

impl GameDriver for StaticBootstrapDriver {
    fn adjudicate(&mut self, cmd: &Command) -> Result<Vec<u8>, DriverError> {
        Ok(match self.dispatch(cmd) {
            Ok(reply) => reply,
            Err(code) => refusal(cmd, code),
        })
    }

    fn adjudicate_for(&mut self, conn: crate::ConnId, cmd: &Command) -> Result<Vec<u8>, DriverError> {
        self.request_connection = Some(conn);
        let reply = self.adjudicate(cmd);
        self.request_connection = None;
        reply
    }

    fn poll_event_lines(&mut self) -> Result<Vec<Vec<u8>>, DriverError> {
        Ok(Vec::new())
    }

    fn poll_routed_events(&mut self) -> Result<Vec<RoutedEvent>, DriverError> {
        if self.walk_mode == WalkExecutionMode::Stepped && !self.world.walk_coordinator.is_empty() {
            let events = self.world.step_coordinated_walks();
            self.apply_walk_events(0, &events, true);
        }
        Ok(std::mem::take(&mut self.pending_events))
    }

    fn take_pending_events(&mut self) -> Vec<RoutedEvent> {
        std::mem::take(&mut self.pending_events)
    }

    fn recorder(&mut self, args: &[String]) -> Result<String, DriverError> {
        Ok(match args.first().map(String::as_str) {
            Some("ring-on") => "recorder=on;ring=on".into(),
            Some("snapshot") => "drivers=".into(),
            Some("push-off") => "push=off".into(),
            _ => "seq=0;more=0".into(),
        })
    }

    fn claimed_sims(&self) -> Vec<u64> {
        let mut sims: Vec<_> = self
            .world
            .authority
            .owners
            .keys()
            .filter_map(|sim| self.ids.kernel_to_wire(*sim))
            .collect();
        sims.sort_unstable();
        sims
    }

    fn owner(&self, sim: u64) -> Option<i32> {
        self.world.authority.owners.iter().find_map(|(kernel, owner)| {
            if self.ids.kernel_to_wire(*kernel) != Some(sim) {
                return None;
            }
            self.players
                .iter()
                .find_map(|(public, player)| (*player == *owner).then_some(*public))
        })
    }

    fn routing_state(&self) -> Option<String> {
        Some(format!(
            "navigate_requests={}|plans_served={}|native_oracle_owned={}|road_place_requests={}|road_place_served={}|road_load_failures={}|active_walks={}|portal_yields={}|{}",
            self.world.navigate_requests,
            self.world.plans_served,
            self.world.native_oracle_owned_text(),
            self.world.road_place_requests,
            self.world.road_place_served,
            self.world.road_load_failures,
            self.world.walk_coordinator.active_count(),
            self.portal_yields_total,
            self.unclaimed_posture_summary_line(),
        ))
    }

    fn snapshot(&mut self, since: i64) -> Result<Option<WorldSnapshot>, DriverError> {
        if since < 0 || since < self.snapshot_tick {
            return Ok(Some(self.snapshot_model()));
        }
        Ok(Some(WorldSnapshot {
            tick: self.snapshot_tick,
            world_name: STATIC_WORLD_NAME.into(),
            save_name: STATIC_SAVE_NAME.into(),
            speed: "Normal".into(),
            sims: Vec::new(),
            objects: Vec::new(),
        }))
    }

    fn probe_sim_state(&mut self, ids: &[u64]) -> Result<String, DriverError> {
        if ids.is_empty() {
            return Ok("-".into());
        }
        if ids.len() > crate::visible_state::PROBE_BATCH {
            return Err(DriverError(
                "visible state probe exceeds PROBE_BATCH limit".into(),
            ));
        }
        self.visible_probe_seq = self.visible_probe_seq.saturating_add(1);
        let mut samples = Vec::with_capacity(ids.len());
        for &wire_sim in ids {
            let Some(pose) = self.sim_poses.get_mut(&wire_sim) else {
                continue;
            };
            if self.visible_probe_seq > 1 {
                let next_hunger = pose.motives[0] - 0.75;
                pose.motives[0] = if next_hunger < 20.0 { 85.0 } else { next_hunger };
                let next_fun = pose.motives[5] - 0.6;
                pose.motives[5] = if next_fun < 20.0 { 80.0 } else { next_fun };
            }
            samples.push(crate::visible_state::Sample::new(
                wire_sim,
                pose.motives,
                pose.buffs.clone(),
            )?);
        }
        crate::visible_state::encode_report(&samples)
    }

    fn release_player(&mut self, public: i32) {
        self.release_player_claims(public, 0, None);
    }
}

fn parse_field<T: std::str::FromStr>(field: &str) -> Result<T, RefusalCode> {
    field.parse().map_err(|_| RefusalCode::BadLine)
}

fn encode_ack(corr: u64, verb: &str, fields: Vec<String>) -> Result<Vec<u8>, RefusalCode> {
    w::encode_ack(&Ack {
        corr,
        verb: verb.to_owned(),
        fields,
    })
    .map(String::into_bytes)
    .map_err(|_| RefusalCode::BadLine)
}

fn refusal(cmd: &Command, code: RefusalCode) -> Vec<u8> {
    w::encode_err(&ErrFrame {
        corr: cmd.corr,
        code,
        verb: cmd.verb.clone(),
        hex_text: String::new(),
    })
    .expect("validated refusal fields")
    .into_bytes()
}

fn refusal_with_text(cmd: &Command, code: RefusalCode, text: &str) -> Vec<u8> {
    w::encode_err(&ErrFrame {
        corr: cmd.corr,
        code,
        verb: cmd.verb.clone(),
        hex_text: m::hex_encode(text),
    })
    .expect("validated refusal fields")
    .into_bytes()
}

fn first_kernel_refusal(replies: &[String]) -> Option<RefusalCode> {
    replies
        .iter()
        .filter(|line| line.starts_with("ERR|"))
        .filter_map(|line| line.split('|').nth(2))
        .filter_map(RefusalCode::parse)
        .find(|code| {
            matches!(
                code,
                RefusalCode::UnauthorizedClientInsertion
                    | RefusalCode::ClientWorldServiceSuppressed
                    | RefusalCode::SlotAlreadyReserved
                    | RefusalCode::NativeOracleOwned
                    | RefusalCode::ClientReselectForbidden
            )
        })
}

fn nav_error_text(error: InputError) -> String {
    match error {
        InputError::NoData => "no navigation data".into(),
        InputError::StaleGeneration => "stale navigation generation".into(),
        InputError::InvalidBinding => "invalid navigation binding".into(),
        InputError::AmbiguousCell => "ambiguous navigation cell".into(),
        InputError::Kernel(k) => format!("{k:?}"),
    }
}
