using System;
using System.Collections.Generic;
using System.Globalization;
using Sims3.Gameplay.Actors;
using Sims3.SimIFace;

namespace SimsOnlineServerHost
{
    // Boundary: IWorld (World.OnRoutingEventCallback). Records every walk of every streamed Sim where the native route
    // follower reports it, the server's game, and rings it as Rm lines.
    //
    // The native follower calls World.OnRoutingEvent through IWorld.RegisterCallbackDelegate, which invokes the public
    // static multicast World.OnRoutingEventCallback (LotManager adds itself there). A travelling event (type 4) fires
    // every interval of a route the follower is walking, set per Sim with Route.SetTravellingEventInterval, and carries
    // the position the follower actually put the Sim at, steering round obstacles included. Live on 2026-12-04: 100 ms
    // apart (p10/p90 93/109), off screen too, sidesteps up to 0.35 m, nothing dropped at 10 Hz for 90+ Sims.
    //
    // Line: Rm|<sim>|<x>|<y>|<z>|<fx>|<fz> (the Sim's place and its facing at the event). The ring's clock line (Ck)
    // ahead of it carries the time, so a client plays it at the server's own spacing (LineClock.cs).
    //
    // The same callback reports where and when the follower ended the walk: Stopped (3, a stop or an interruption),
    // AtDestination (5) and Failed (6). Each becomes Re|<sim>|<type>|<x>|<y>|<z>|<fx>|<fz>, the last point of the walk's
    // trajectory, so a client ends its copy's walk on the server's own stop point at the server's own time and
    // estimates nothing.
    //
    // The handler goes first in the multicast, so the multicast's return value stays the game's handler's. It never
    // throws into the native caller.
    internal static class RouteMotionRecorder
    {
        // 10 Hz: the spike's rate. The client tracker's delay must stay above it plus a tick (walk.track-delay-ms).
        internal const float IntervalSeconds = 0.1f;
        private const uint Stopped = 3u;
        private const uint Travelling = 4u;
        private const uint AtDestination = 5u;
        private const uint Failed = 6u;
        private const int MaxArmed = 4096;

        private static World.OnRoutingEventHandler sHandler;
        private static readonly Dictionary<ulong, bool> sArmed = new Dictionary<ulong, bool>();
        private static long sLines, sEnds, sEvents, sErrors, sArms;

        internal static bool Installed { get { return sHandler != null; } }

        internal static string Install()
        {
            if (sHandler != null)
            {
                return "rm=on";
            }

            try
            {
                sHandler = new World.OnRoutingEventHandler(OnRoutingEvent);
                World.OnRoutingEventCallback = (World.OnRoutingEventHandler)Delegate.Combine(sHandler, World.OnRoutingEventCallback);
                return "rm=on";
            }
            catch (Exception)
            {
                sHandler = null;
                SwallowedErrors.Note();
                return "rm=err";
            }
        }

        // A Sim the stream carries (PublishPositions' targets): its route reports travelling events from now on. Once per
        // Sim; the interval belongs to the Sim and outlives its routes (spike: one call, minutes of walks).
        internal static void Arm(ulong simId)
        {
            if (sHandler == null || sArmed.ContainsKey(simId))
            {
                return;
            }

            if (sArmed.Count >= MaxArmed)
            {
                sArmed.Clear(); // ids of Sims long gone; the streamed ones re-arm on their next publish
            }

            sArmed[simId] = true;
            try
            {
                Route.SetTravellingEventInterval(new ObjectGuid(simId), IntervalSeconds);
                sArms++;
            }
            catch (Exception)
            {
                sErrors++;
            }
        }

        private static bool OnRoutingEvent(object sender, World.OnRoutingEventArgs e)
        {
            try
            {
                sEvents++;
                if (e == null || !SacsRecorder.RingEnabled)
                {
                    return false;
                }

                uint type = e.Type;
                bool end = type == Stopped || type == AtDestination || type == Failed;
                if (type != Travelling && !end)
                {
                    return false;
                }

                ulong id = e.SimObjId.Value;
                if (!sArmed.ContainsKey(id))
                {
                    return false;
                }

                Vector3 p = e.Position;
                float fx = 0f;
                float fz = 0f;
                Sim sim = e.SimObjId.ObjectFromId<Sim>();
                if (sim != null)
                {
                    Vector3 f = sim.ForwardVector;
                    fx = f.x;
                    fz = f.z;
                }

                CultureInfo c = CultureInfo.InvariantCulture;
                string place = p.x.ToString("R", c) + "|" + p.y.ToString("R", c) + "|" + p.z.ToString("R", c) + "|"
                    + fx.ToString("R", c) + "|" + fz.ToString("R", c);
                if (end)
                {
                    SacsRecorder.RingLine("Re|" + id.ToString(c) + "|" + type.ToString(c) + "|" + place);
                    sEnds++;
                }
                else
                {
                    SacsRecorder.RingLine("Rm|" + id.ToString(c) + "|" + place);
                    sLines++;
                }
            }
            catch (Exception)
            {
                sErrors++;
            }

            return false;
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return (sHandler != null ? "on" : "off") + " armed " + sArmed.Count.ToString(c) + " arms " + sArms.ToString(c)
                + " events " + sEvents.ToString(c) + " lines " + sLines.ToString(c) + " ends " + sEnds.ToString(c)
                + " errors " + sErrors.ToString(c);
        }
    }
}
