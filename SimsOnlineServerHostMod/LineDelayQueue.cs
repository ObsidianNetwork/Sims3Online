// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // Client side: the order and the due times of stream lines that wait a fixed delay before they are applied
    // (LineDelay.cs has the reason and the game side). No engine types here, so the order rules have unit tests.
    //
    // Rules:
    //   - A batch is due its delay after it arrived, and never before a batch that arrived earlier: when the delay is
    //     turned down while batches wait, the newer ones still follow the older ones.
    //   - A Sim whose walk line (Rs) waits in the queue counts as about to walk, so a transform of it that arrives
    //     meanwhile is not taken for a moving object.
    //   - A batch carries the presentation session it was queued under (PresentationSession). A reset drops every
    //     waiting batch (Drop), and a batch from an older session that is applied anyway is rejected at apply: its ids
    //     resolve then, so it would land on the objects the reset rebuilt.
    internal sealed class LineDelayQueue : ISessionOwned
    {
        internal sealed class Batch
        {
            public string[] Lines;
            public long ArrivedMs;
            public long DueMs;
            public string[] Walkers; // the Sims with a walk line in this batch
            public int Generation; // the presentation session it was queued under
        }

        private readonly List<Batch> mQueue = new List<Batch>();
        private int mHead;
        private long mLastDueMs;
        private readonly Dictionary<string, int> mPendingWalks = new Dictionary<string, int>();
        private int mGeneration;

        // Each line a reset drops, for the caller's skip record; null: only counted.
        internal SessionLineSink Dropped;

        internal int Waiting
        {
            get { return mQueue.Count - mHead; }
        }

        public string Name
        {
            get { return "lineDelay"; }
        }

        // The session new batches are stamped with.
        internal int Generation
        {
            get { return mGeneration; }
        }

        // A new session: every waiting batch goes. Returns the lines dropped.
        public int Drop(int newGeneration)
        {
            mGeneration = newGeneration;
            int lines = 0;
            for (int i = mHead; i < mQueue.Count; i++)
            {
                Batch batch = mQueue[i];
                if (batch == null || batch.Lines == null)
                {
                    continue;
                }

                lines += batch.Lines.Length;
                for (int k = 0; Dropped != null && k < batch.Lines.Length; k++)
                {
                    Dropped(batch.Lines[k]);
                }
            }

            mQueue.Clear();
            mHead = 0;
            mLastDueMs = 0;
            mPendingWalks.Clear();
            return lines;
        }

        // True while a walk line of this Sim waits here.
        internal bool WalkPending(string simId)
        {
            return simId != null && mPendingWalks.ContainsKey(simId);
        }

        internal void Add(string[] lines, long nowMs, double delayMs)
        {
            if (lines == null || lines.Length == 0)
            {
                return;
            }

            Batch batch = new Batch();
            batch.Lines = lines;
            batch.ArrivedMs = nowMs;
            batch.Generation = mGeneration;
            long due = nowMs + (long)Math.Max(0.0, delayMs);
            batch.DueMs = due > mLastDueMs ? due : mLastDueMs;
            mLastDueMs = batch.DueMs;
            List<string> walkers = null;
            for (int i = 0; i < lines.Length; i++)
            {
                if (Field(lines[i], 1) != "Rs")
                {
                    continue;
                }

                string sim = Field(lines[i], 2);
                if (sim == null)
                {
                    continue;
                }

                if (walkers == null)
                {
                    walkers = new List<string>();
                }

                walkers.Add(sim);
                int count;
                mPendingWalks.TryGetValue(sim, out count);
                mPendingWalks[sim] = count + 1;
            }

            batch.Walkers = walkers == null ? null : walkers.ToArray();
            mQueue.Add(batch);
        }

        // The oldest batch when its time has come, otherwise null, left in the queue (piece 7: the budget prices it
        // before Next takes it).
        internal Batch Peek(long nowMs)
        {
            if (mHead >= mQueue.Count)
            {
                return null;
            }

            Batch batch = mQueue[mHead];
            return batch.DueMs > nowMs ? null : batch;
        }

        // The oldest batch when its time has come, otherwise null. Its walk lines no longer count as waiting.
        internal Batch Next(long nowMs)
        {
            if (mHead >= mQueue.Count)
            {
                return null;
            }

            Batch batch = mQueue[mHead];
            if (batch.DueMs > nowMs)
            {
                return null;
            }

            mQueue[mHead] = null;
            mHead++;
            if (mHead == mQueue.Count)
            {
                mQueue.Clear();
                mHead = 0;
            }
            else if (mHead >= 256)
            {
                mQueue.RemoveRange(0, mHead);
                mHead = 0;
            }

            for (int i = 0; batch.Walkers != null && i < batch.Walkers.Length; i++)
            {
                int count;
                if (mPendingWalks.TryGetValue(batch.Walkers[i], out count))
                {
                    if (count <= 1)
                    {
                        mPendingWalks.Remove(batch.Walkers[i]);
                    }
                    else
                    {
                        mPendingWalks[batch.Walkers[i]] = count - 1;
                    }
                }
            }

            return batch;
        }

        // Field number index (from 0) of a line whose fields are separated by '|', without splitting the line; null
        // when the line has fewer fields.
        internal static string Field(string line, int index)
        {
            if (line == null)
            {
                return null;
            }

            int start = 0;
            for (int i = 0; i < index; i++)
            {
                int bar = line.IndexOf('|', start);
                if (bar < 0)
                {
                    return null;
                }

                start = bar + 1;
            }

            int end = line.IndexOf('|', start);
            return end < 0 ? line.Substring(start) : line.Substring(start, end - start);
        }

        private static bool IsInWorldSetTransform(string matText)
        {
            if (matText == null)
            {
                return false;
            }

            string[] p = matText.Split('~');
            if (p.Length < 15)
            {
                return false;
            }

            float x, y, z;
            CultureInfo c = CultureInfo.InvariantCulture;
            if (!float.TryParse(p[12], NumberStyles.Float, c, out x)
                || !float.TryParse(p[13], NumberStyles.Float, c, out y)
                || !float.TryParse(p[14], NumberStyles.Float, c, out z))
            {
                return false;
            }

            return !VehicleTravel.IsOutOfWorldPosition(x, y, z);
        }

        private static bool IsInWorldVehiclePose(string line)
        {
            string xText = Field(line, 4);
            string yText = Field(line, 5);
            string zText = Field(line, 6);
            if (xText == null || yText == null || zText == null)
            {
                return false;
            }

            float x, y, z;
            CultureInfo c = CultureInfo.InvariantCulture;
            if (!float.TryParse(xText, NumberStyles.Float, c, out x)
                || !float.TryParse(yText, NumberStyles.Float, c, out y)
                || !float.TryParse(zText, NumberStyles.Float, c, out z))
            {
                return false;
            }

            return !VehicleTravel.IsOutOfWorldPosition(x, y, z);
        }

        private static void ClearPoseBarriers(Dictionary<string, bool> seenPose, string id)
        {
            if (id == null || id.Length == 0 || seenPose.Count == 0)
            {
                return;
            }

            seenPose.Remove("Vp|" + id);
            seenPose.Remove("Ob|" + id);
            seenPose.Remove("Pz|" + id);
        }

        // Coalesces redundant intermediate pose lines (Vp, in-world Ob|SetTransform:m, Pz) and
        // adjacent Ck ticks during backlog drain while preserving every lifecycle, SACS, attachment,
        // posture, route, and out-of-world barrier in exact order.
        internal static string[] CoalesceBacklogLines(IList<string> lines)
        {
            if (lines == null || lines.Count <= 1)
            {
                if (lines == null)
                {
                    return new string[0];
                }

                string[] single = new string[lines.Count];
                for (int i = 0; i < lines.Count; i++)
                {
                    single[i] = lines[i];
                }
                return single;
            }

            Dictionary<string, bool> seenPose = new Dictionary<string, bool>();
            List<string> reversed = new List<string>(lines.Count);
            bool hasKeptCkSinceContent = false;

            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line == null)
                {
                    continue;
                }

                string kind = Field(line, 1);
                if (kind == "Ck")
                {
                    if (!hasKeptCkSinceContent)
                    {
                        reversed.Add(line);
                        hasKeptCkSinceContent = true;
                    }
                    continue;
                }

                string obj = Field(line, 2);
                bool isPose = false;
                if (kind == "Vp" && obj != null && obj != "rt" && IsInWorldVehiclePose(line))
                {
                    isPose = true;
                }
                else if (kind == "Ob" && obj != null && Field(line, 3) == "SetTransform:m"
                    && IsInWorldSetTransform(Field(line, 4)))
                {
                    isPose = true;
                }
                else if (kind == "Pz" && obj != null)
                {
                    isPose = true;
                }

                if (isPose)
                {
                    string key = kind + "|" + obj;
                    if (seenPose.ContainsKey(key))
                    {
                        continue;
                    }

                    seenPose[key] = true;
                    reversed.Add(line);
                    hasKeptCkSinceContent = false;
                    continue;
                }

                reversed.Add(line);
                hasKeptCkSinceContent = false;
                ClearPoseBarriers(seenPose, obj);
                if (kind == "T" || kind == "Tx" || kind == "B" || kind == "U" || kind == "Vh")
                {
                    ClearPoseBarriers(seenPose, Field(line, 3));
                }
            }

            string[] result = new string[reversed.Count];
            for (int i = 0; i < reversed.Count; i++)
            {
                result[i] = reversed[reversed.Count - 1 - i];
            }

            return result;
        }
    }
}
