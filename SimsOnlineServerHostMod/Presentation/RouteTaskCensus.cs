using System;
using System.Collections;
using System.Reflection;

namespace SimsOnline.Presentation
{
    internal sealed class RouteTaskDetail
    {
        internal ulong Owner;
        internal ulong TaskId;
        internal object TaskReference;
        internal int Generation;
        internal string Module;
        internal string ModuleMvid;
        internal bool EntryKnown;
        internal int EntryGeneration;
        internal bool Running;
        internal bool Pending;
        internal bool StopRequested;
        internal bool Current;
        internal bool TurnOnly;
        internal bool ServerEnded;
        internal long AgeMs = -1L;      // since the entry's walk began (StartedUtc), -1 unknown
        internal long StopAgeMs = -1L;  // since its stop was asked (StopRequestedUtc), -1 none

        internal string Describe()
        {
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
            return Owner.ToString(c) + "|" + Generation.ToString(c) + "|" + Module + "|" + ModuleMvid
                + "|" + (EntryKnown ? "1" : "0") + "|" + EntryGeneration.ToString(c) + "|" + (Running ? "1" : "0")
                + "|" + (Pending ? "1" : "0") + "|" + (StopRequested ? "1" : "0") + "|" + (Current ? "1" : "0");
        }

        // The refusal's words for one task: sim@task(module) gen n/entry m, the entry's flags, the walk's kind and ages.
        internal string Explain()
        {
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
            string text = Owner.ToString(c) + "@" + TaskId.ToString(c) + "(" + Module + " gen " + Generation.ToString(c);
            if (!EntryKnown) return text + ", no entry)";
            return text + "/entry " + EntryGeneration.ToString(c) + (Running ? " running" : "") + (Pending ? " pending" : "")
                + (StopRequested ? " stop:" + StopAgeMs.ToString(c) + "ms" : "") + (Current ? " route" : " no-route")
                + (TurnOnly ? " turn" : " walk") + (ServerEnded ? " server-ended" : "") + " age:" + AgeMs.ToString(c) + "ms)";
        }
    }

    // PURE reflection reader. RefObj retains each task in ScriptCore's task hash until DerefObj;
    // OneShotFunctionTask keeps its function delegate through execution, including yielded calls.
    // Count callbacks from every loaded presentation assembly, including retired generations.
    internal static class RouteTaskCensus
    {
        internal static int Count(Type registry, Type oneShot)
        {
            return Read(registry, oneShot, null);
        }

        internal static RouteTaskDetail[] Details(Type registry, Type oneShot)
        {
            System.Collections.Generic.List<RouteTaskDetail> details = new System.Collections.Generic.List<RouteTaskDetail>();
            Read(registry, oneShot, details);
            return details.ToArray();
        }

        private static int Read(Type registry, Type oneShot, System.Collections.Generic.List<RouteTaskDetail> details)
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            FieldInfo hash = registry == null ? null : registry.GetField("mObjHash", flags);
            FieldInfo function = oneShot == null ? null : oneShot.GetField("mFunction", BindingFlags.Instance | BindingFlags.NonPublic);
            IDictionary tasks = hash == null ? null : hash.GetValue(null) as IDictionary;
            if (tasks == null || tasks.Count > 1000000 || function == null || !typeof(Delegate).IsAssignableFrom(function.FieldType))
            {
                throw new InvalidOperationException("native route task census unavailable");
            }

            int size = tasks.Count;
            int seen = 0;
            int routes = 0;
            foreach (DictionaryEntry pair in tasks)
            {
                seen++;
                if (pair.Value == null)
                {
                    throw new InvalidOperationException("native task census contains a null task");
                }

                if (!oneShot.IsInstanceOfType(pair.Value))
                {
                    continue;
                }

                Delegate callback = function.GetValue(pair.Value) as Delegate;
                if (callback == null)
                {
                    throw new InvalidOperationException("native one-shot task callback unavailable");
                }

                Delegate[] calls = callback.GetInvocationList();
                for (int i = 0; i < calls.Length; i++)
                {
                    Type owner = calls[i].Method.DeclaringType;
                    if (owner != null && owner.FullName == "SimsOnline.Presentation.Walks+ClientRouteRunner")
                    {
                        routes++;
                        if (details != null)
                        {
                            if (routes > 1024) throw new InvalidOperationException("retained route details exceed bound");
                            RouteTaskDetail detail = Detail(calls[i], owner);
                            if (!(pair.Key is ulong) || (ulong)pair.Key == 0uL)
                                throw new InvalidOperationException("retained route task registry id unavailable");
                            detail.TaskId = (ulong)pair.Key;
                            detail.TaskReference = pair.Value;
                            details.Add(detail);
                        }
                    }
                }
            }

            if (seen != size || tasks.Count != size)
            {
                throw new InvalidOperationException("native task census changed during observation");
            }

            return routes;
        }

        private static object Value(Type type, object instance, string name, Type expected)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null || field.FieldType != expected)
                throw new InvalidOperationException("retained route field unavailable: " + name);
            return field.GetValue(instance);
        }

        private static object Optional(Type type, object instance, string name)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field == null ? null : field.GetValue(instance);
        }

        private static long AgeMs(object utc)
        {
            if (!(utc is DateTime) || (DateTime)utc == default(DateTime)) return -1L;
            return (long)(DateTime.UtcNow - (DateTime)utc).TotalMilliseconds;
        }

        private static RouteTaskDetail Detail(Delegate callback, Type runner)
        {
            object target = callback.Target;
            if (target == null) throw new InvalidOperationException("retained route callback target unavailable");
            RouteTaskDetail detail = new RouteTaskDetail();
            detail.Owner = (ulong)Value(runner, target, "mSim", typeof(ulong));
            if (detail.Owner == 0uL) throw new InvalidOperationException("retained route owner unavailable");
            detail.Generation = Generation(target);
            detail.Module = runner.Assembly.GetName().Name;
            detail.ModuleMvid = runner.Assembly.ManifestModule.ModuleVersionId.ToString();
            Type walks = runner.DeclaringType;
            FieldInfo routes = walks == null ? null : walks.GetField("sClientRoutes", BindingFlags.Static | BindingFlags.NonPublic);
            IDictionary entries = routes == null ? null : routes.GetValue(null) as IDictionary;
            if (entries == null) throw new InvalidOperationException("retained route module dictionary unavailable");
            object entry = entries.Contains(detail.Owner) ? entries[detail.Owner] : null;
            detail.EntryKnown = entry != null;
            detail.EntryGeneration = -1;
            if (entry != null)
            {
                Type entryType = entry.GetType();
                detail.EntryGeneration = (int)Value(entryType, entry, "Generation", typeof(int));
                detail.Running = (bool)Value(entryType, entry, "Running", typeof(bool));
                detail.Pending = (bool)Value(entryType, entry, "Pending", typeof(bool));
                detail.StopRequested = (bool)Value(entryType, entry, "StopRequested", typeof(bool));
                FieldInfo current = entryType.GetField("Current", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (current == null) throw new InvalidOperationException("retained route current field unavailable");
                detail.Current = current.GetValue(entry) != null;
                // What the refusal names besides the flags: the walk's kind and how long it and its stop have been
                // out. Optional: a retired generation's entry may not have them.
                detail.TurnOnly = Optional(entryType, entry, "TurnOnly") as bool? ?? false;
                detail.ServerEnded = Optional(entryType, entry, "ServerEnded") as bool? ?? false;
                detail.AgeMs = AgeMs(Optional(entryType, entry, "StartedUtc"));
                detail.StopAgeMs = detail.StopRequested ? AgeMs(Optional(entryType, entry, "StopRequestedUtc")) : -1L;
            }
            return detail;
        }

        internal static int Generation(object target)
        {
            Type runner = target.GetType();
            FieldInfo oldGeneration = runner.GetField("mGeneration", BindingFlags.Instance | BindingFlags.NonPublic);
            if (oldGeneration != null)
            {
                if (oldGeneration.FieldType != typeof(int)) throw new InvalidOperationException("retained route generation type unavailable");
                int generation = (int)oldGeneration.GetValue(target);
                if (generation < 0) throw new InvalidOperationException("retained route generation invalid");
                return generation;
            }
            else
            {
                FieldInfo runField = runner.GetField("mRun", BindingFlags.Instance | BindingFlags.NonPublic);
                // The pre-ledger runner retained only mSim. Its local stack generation is
                // unavailable here; the current dictionary's generation cannot stand in for it.
                if (runField == null) return -1;
                object run = runField == null ? null : runField.GetValue(target);
                if (run == null) throw new InvalidOperationException("retained route ownership token unavailable");
                int generation = (int)Value(run.GetType(), run, "Generation", typeof(int));
                if (generation < 0) throw new InvalidOperationException("retained route generation invalid");
                return generation;
            }
        }

        internal static int CountLoaded()
        {
            Type registry;
            Type oneShot;
            Loaded(out registry, out oneShot);
            return Count(registry, oneShot);
        }

        internal static RouteTaskDetail[] DetailsLoaded()
        {
            Type registry;
            Type oneShot;
            Loaded(out registry, out oneShot);
            return Details(registry, oneShot);
        }

        private static void Loaded(out Type registry, out Type oneShot)
        {
            registry = null;
            oneShot = null;
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type candidate = assemblies[i].GetType("ScriptCore.Simulator");
                if (candidate != null)
                {
                    if (registry != null) throw new InvalidOperationException("multiple simulator task registries");
                    registry = candidate;
                }

                candidate = assemblies[i].GetType("Sims3.Gameplay.OneShotFunctionTask");
                if (candidate != null)
                {
                    if (oneShot != null) throw new InvalidOperationException("multiple gameplay one-shot task types");
                    oneShot = candidate;
                }
            }

        }
    }
}
