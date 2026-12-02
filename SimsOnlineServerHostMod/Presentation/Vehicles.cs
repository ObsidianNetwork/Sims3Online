using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Objects.Vehicles;
using Sims3.SimIFace;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // display only. Never PutInDriver/PutInPassenger, DoRoute, or construct a
    // SittingInVehicle posture: those execute gameplay. The server supplies the seat and poses.
    internal static class Vehicles
    {
        private sealed class Attachment
        {
            internal ObjectGuid Sim;
            internal ObjectGuid Vehicle;
            internal uint Seat;
        }

        private static readonly VehicleTravel sTravel = new VehicleTravel();
        private static readonly Dictionary<ulong, Attachment> sAttached = new Dictionary<ulong, Attachment>();
        private static readonly Dictionary<ulong, VehicleTravel.Pose> sApplied = new Dictionary<ulong, VehicleTravel.Pose>();
        private static long sErrors;

        internal static bool HoldsPosition(ulong localSim)
        {
            foreach (VehicleTravel.Rider rider in sTravel.Riders)
            {
                if (rider.Phase != "release" && PresentationApi.ReplayObject(rider.Sim).Value == localSim)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsOutOfWorld(Vector3 p)
        {
            return VehicleTravel.IsOutOfWorldPosition(p.x, p.y, p.z);
        }

        private static bool IsVehicleReady(ObjectGuid localVehicle, out GameObject vehicleObj)
        {
            vehicleObj = null;
            if (!localVehicle.IsValid || !Sims3.SimIFace.Objects.IsValid(localVehicle))
            {
                return false;
            }

            vehicleObj = localVehicle.ObjectFromId<GameObject>();
            if (vehicleObj == null || vehicleObj.HasBeenDestroyed)
            {
                return false;
            }

            return !IsOutOfWorld(vehicleObj.Position) && World.ObjectGetHiddenFlags(localVehicle) == 0u;
        }

        internal static bool EscapeStrandedForSim(ObjectGuid localSim, bool serverStandingOrReleased)
        {
            return EscapeStrandedParent(localSim, ObjectGuid.InvalidObjectGuid, serverStandingOrReleased);
        }

        private static bool DetachSimFromSlot(ObjectGuid simObj)
        {
            bool detached = Slots.DetachFromSlot(simObj);
            if (detached && simObj.ObjectFromId<Sim>() != null)
            {
                World.AddObjectToScene(simObj);
            }
            return detached;
        }

        private static bool EscapeStrandedParent(ObjectGuid localSim, ObjectGuid releasedVehicle, bool serverStandingOrReleased)
        {
            if (!localSim.IsValid)
            {
                return false;
            }

            ObjectGuid parent = Slots.GetParentId(localSim);
            if (!parent.IsValid)
            {
                return false;
            }

            Sim sim = localSim.ObjectFromId<Sim>();
            GameObject parentObj = parent.ObjectFromId<GameObject>();
            bool parentValid = Sims3.SimIFace.Objects.IsValid(parent) && parentObj != null && !parentObj.HasBeenDestroyed;
            bool parentOutOfWorld = parentValid && IsOutOfWorld(parentObj.Position);
            bool simOutOfWorld = sim != null && IsOutOfWorld(sim.Position);
            bool parentHidden = parentValid && World.ObjectGetHiddenFlags(parent) != 0u;
            bool parentIsVehicle = parentObj is PresentationObject || parentObj is Vehicle;
            bool parentIsSim = parentObj is Sim;
            bool serverOnObject = PresentationApi.ServerSimOnObject(localSim.Value);
            bool matchesReleased = releasedVehicle.IsValid && parent == releasedVehicle;

            if (!VehicleTravel.IsStrandedParent(true, parentValid, parentOutOfWorld, simOutOfWorld,
                parentHidden, parentIsVehicle, serverStandingOrReleased, matchesReleased, parentIsSim, serverOnObject))
            {
                return false;
            }

            DetachSimFromSlot(localSim);
            ForgetAttached(localSim, parent);
            return true;
        }

        private static void ForgetAttached(ObjectGuid localSim, ObjectGuid parent)
        {
            List<ulong> removeKeys = null;
            foreach (KeyValuePair<ulong, Attachment> pair in sAttached)
            {
                if (pair.Value.Sim == localSim && (!parent.IsValid || pair.Value.Vehicle == parent))
                {
                    (removeKeys = removeKeys ?? new List<ulong>()).Add(pair.Key);
                }
            }

            if (removeKeys != null)
            {
                for (int i = 0; i < removeKeys.Count; i++)
                {
                    sAttached.Remove(removeKeys[i]);
                }
            }
        }

        internal static bool Replay(string[] fields)
        {
            if (!sTravel.Apply(fields))
            {
                return false;
            }

            if (fields[1] == "Vh")
            {
                ulong localSim = PresentationApi.ReplayObject(ulong.Parse(fields[2], CultureInfo.InvariantCulture)).Value;
                Walks.ForgetMirror(localSim);
                if (sTravel.Holds(ulong.Parse(fields[2], CultureInfo.InvariantCulture)))
                {
                    Walks.TakeVehicleOwnership(localSim);
                }
            }
            Tick();
            if (fields[1] == "Vh" && fields[5] == "release")
            {
                Walks.ReleaseVehicleOwnership(PresentationApi.ReplayObject(ulong.Parse(fields[2], CultureInfo.InvariantCulture)).Value);
            }
            return true;
        }

        private static void Detach(Attachment attachment)
        {
            if (Slots.GetParentId(attachment.Sim) == attachment.Vehicle)
            {
                DetachSimFromSlot(attachment.Sim);
            }
        }

        private static long UtcMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        internal static bool ReleaseIfStale(ulong localSim)
        {
            long nowMs = UtcMs();
            bool serverStanding = PresentationApi.ServerSimStanding(localSim);
            List<VehicleTravel.Rider> released = null;
            foreach (VehicleTravel.Rider rider in sTravel.Riders)
            {
                if (rider.Phase != "ride" && rider.Phase != "enter")
                {
                    continue;
                }

                ObjectGuid simObj = PresentationApi.ReplayObject(rider.Sim);
                if (!simObj.IsValid || simObj.Value != localSim)
                {
                    continue;
                }

                ObjectGuid vehObj = rider.Vehicle == 0uL
                    ? ObjectGuid.InvalidObjectGuid
                    : PresentationApi.ReplayObject(rider.Vehicle);
                if (sTravel.ObserveRideState(rider.Sim, vehObj.IsValid, serverStanding, nowMs))
                {
                    (released = released ?? new List<VehicleTravel.Rider>()).Add(rider);
                }
            }

            if (released == null)
            {
                return false;
            }

            ObjectGuid simGuid = new ObjectGuid(localSim);
            for (int i = 0; i < released.Count; i++)
            {
                VehicleTravel.Rider r = released[i];
                Attachment old;
                if (sAttached.TryGetValue(r.Sim, out old))
                {
                    Detach(old);
                    sAttached.Remove(r.Sim);
                }

                EscapeStrandedParent(simGuid, PresentationApi.ReplayObject(r.Vehicle), true);
            }

            Walks.ReleaseVehicleOwnership(localSim);
            return true;
        }

        internal static void Tick()
        {
            // Move the parent before attaching its passengers; late-join Vh may precede Vp.
            foreach (KeyValuePair<ulong, VehicleTravel.Pose> pair in sTravel.Poses)
            {
                try
                {
                    GameObject vehicle = PresentationApi.ReplayObject(pair.Key).ObjectFromId<GameObject>();
                    VehicleTravel.Pose applied;
                    if (vehicle == null || vehicle.HasBeenDestroyed
                        || (sApplied.TryGetValue(pair.Key, out applied) && ReferenceEquals(applied, pair.Value)))
                    {
                        continue;
                    }

                    VehicleTravel.Pose p = pair.Value;
                    if (!IsOutOfWorld(new Vector3(p.X, p.Y, p.Z)))
                    {
                        vehicle.SetPosition(new Vector3(p.X, p.Y, p.Z));
                    }
                    if (p.ForwardX * p.ForwardX + p.ForwardZ * p.ForwardZ > 0f)
                    {
                        vehicle.SetForward(new Vector3(p.ForwardX, 0f, p.ForwardZ));
                    }

                    sApplied[pair.Key] = p;
                }
                catch (Exception)
                {
                    sErrors++;
                }
            }

            long nowMs = UtcMs();
            foreach (VehicleTravel.Rider rider in sTravel.Riders)
            {
                try
                {
                    Attachment old;
                    sAttached.TryGetValue(rider.Sim, out old);
                    ObjectGuid localSim = PresentationApi.ReplayObject(rider.Sim);
                    ObjectGuid localVehicle = rider.Vehicle == 0uL
                        ? ObjectGuid.InvalidObjectGuid
                        : PresentationApi.ReplayObject(rider.Vehicle);
                    bool releasedStale = false;
                    if (rider.Phase == "ride" || rider.Phase == "enter")
                    {
                        bool serverStanding = localSim.IsValid && PresentationApi.ServerSimStanding(localSim.Value);
                        releasedStale = sTravel.ObserveRideState(rider.Sim, localVehicle.IsValid, serverStanding, nowMs);
                    }

                    if (rider.Phase != "release" && localSim.IsValid)
                    {
                        PresentationApi.MarkStreamPositioned(localSim.Value);
                    }

                    if (old != null && (rider.Phase != "ride" || old.Sim != localSim
                        || old.Vehicle != localVehicle || old.Seat != rider.Seat))
                    {
                        Detach(old);
                        sAttached.Remove(rider.Sim);
                        old = null;
                    }

                    if (releasedStale && localSim.IsValid)
                    {
                        Walks.ReleaseVehicleOwnership(localSim.Value);
                    }

                    // Escape copies attached via an earlier raw T or missed U when the ride ends or enters,
                    // even if the vehicle object was destroyed/hidden or moved out of world (-20000).
                    if (rider.Phase == "release" && localSim.IsValid)
                    {
                        EscapeStrandedParent(localSim, localVehicle, true);
                        continue;
                    }

                    if (rider.Phase != "ride" || !localSim.IsValid || !localVehicle.IsValid)
                    {
                        continue;
                    }

                    Sim sim = localSim.ObjectFromId<Sim>();
                    GameObject vehicleObj;
                    if (sim == null || !IsVehicleReady(localVehicle, out vehicleObj))
                    {
                        if (old != null)
                        {
                            Detach(old);
                            sAttached.Remove(rider.Sim);
                        }
                        EscapeStrandedParent(localSim, ObjectGuid.InvalidObjectGuid, false);
                        if (Slots.GetParentId(localSim) == localVehicle)
                        {
                            DetachSimFromSlot(localSim);
                        }
                        continue;
                    }

                    // A pre-existing streamed slot attachment is also ours to release, and a stranded
                    // parent (missing, -20000, or hidden vehicle) must not block the ride or trap the copy.
                    ObjectGuid parent = Slots.GetParentId(localSim);
                    if (parent.IsValid && parent != localVehicle)
                    {
                        if (EscapeStrandedParent(localSim, ObjectGuid.InvalidObjectGuid, false))
                        {
                            parent = Slots.GetParentId(localSim);
                        }
                        if (parent.IsValid && parent != localVehicle)
                        {
                            continue;
                        }
                    }

                    // Do not race RouteSlotCoordinator's pending T fence or an active native route run
                    // while boarding; attaching here before T replays causes first-slot-apply-failed fault.
                    bool alreadyOnVehicle = parent == localVehicle;
                    if (VehicleTravel.ShouldDeferVehicleSlotAttach(alreadyOnVehicle, Walks.HasPendingAttachment(localSim.Value)))
                    {
                        continue;
                    }

                    if (!alreadyOnVehicle
                        && (int)Slots.AttachToSlot(localSim, localVehicle, rider.Seat, true, false) != 0)
                    {
                        continue;
                    }

                    Attachment next = new Attachment();
                    next.Sim = localSim;
                    next.Vehicle = localVehicle;
                    next.Seat = rider.Seat;
                    sAttached[rider.Sim] = next;
                }
                catch (Exception)
                {
                    sErrors++;
                }
            }
        }

        internal static void Reset()
        {
            foreach (Attachment attachment in sAttached.Values)
            {
                try
                {
                    Detach(attachment);
                }
                catch (Exception)
                {
                    sErrors++;
                }
            }

            sAttached.Clear();
            sApplied.Clear();
            sTravel.Clear();
        }

        internal static string Report()
        {
            return "attached:" + sAttached.Count.ToString(CultureInfo.InvariantCulture)
                + "/errors:" + sErrors.ToString(CultureInfo.InvariantCulture);
        }
    }
}
