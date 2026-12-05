using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Compiles the gib death path ahead of the first gib (#1863 D5).
    ///
    /// <para><b>Why.</b> The first gib of a game process cost 58-82 ms against 17-32 ms steady, and the
    /// first Full another 45-60 ms: Mono's JIT compiles each managed method on its first call, and
    /// nothing compiled this path ahead (<see cref="BloodFXGibPrewarm"/> warms Unity objects only).
    /// The cost is per process, not per round, so it is paid here once, from the main menu on.</para>
    ///
    /// <para><b>How.</b> <c>method.MethodHandle.GetFunctionPointer()</c> compiles a method on Mono's
    /// JIT and runs none of its code (<c>RuntimeHelpers.PrepareMethod</c> is a no-op on Mono).
    /// A tick on <see cref="BloodFXRuntimeDriver"/> compiles for at most
    /// <see cref="SliceMilliseconds"/> a frame, always at least one method, walking the death-path
    /// types first (<see cref="Rank"/>) with their nested closures and iterators. Declared methods
    /// and instance constructors only: static constructors are not compiled directly, but Mono may
    /// run a type's class initializer when it compiles one of its methods. The walked types' static
    /// initializers were audited for #1863 and only build collections, constants or shader IDs, so a
    /// new walked type must keep its static initializers free of config, round or asset access.
    /// Generic types and methods are skipped (the JIT compiles each closed
    /// instantiation separately), so <see cref="WarmExplicit"/> touches the struct-instantiated
    /// generics and the lazy reflection by hand once, in the first tick. The warm is local to each
    /// peer, sends nothing and reads no game state, so it is safe while a gib already happens.</para>
    ///
    /// <para><b>Optional plugins.</b> This assembly references the game and the libraries BepInEx
    /// ships, and no optional Y4NGZ plugin (no plugin reference, no dependency attribute, no
    /// Chainloader lookup), so there is no bridge type to skip. A method whose types do not
    /// resolve fails inside <c>GetFunctionPointer</c> and is counted in the completion line's
    /// failed total, never logged per method.</para>
    /// </summary>
    internal static class BloodFXGibCodeWarm
    {
        // Compile/MethodsOf/Compilable deliberately copy BlacksiteRuntimePrewarm: BloodVFX cannot reference Contracted or Y4NGZCore.
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";
        private const double SliceMilliseconds = 1.5;

        private const BindingFlags DeclaredMethods = BindingFlags.Instance | BindingFlags.Static
            | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private const BindingFlags DeclaredConstructors = BindingFlags.Instance
            | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        // Compile order (see Rank): the exact names of FirstTypes, then every type named like
        // PrefixTypes, then the exact names of ThenTypes, then WirePrefix, then LastTypes.
        private static readonly string[] FirstTypes =
        {
            "BloodFXGibPatches", "BloodFXPatches", "BloodFXGibImpactPatches",
        };

        private static readonly string[] PrefixTypes = { "BloodFXGib", "BloodFXDecal", "BloodFXHeadBody", "BloodFXHeadBurst" };

        private static readonly string[] ThenTypes =
        {
            "BloodFXDirector", "BloodFXBodyWounds", "BloodFXBodyDecals", "BloodFXWoundBones", "BloodFXRigidFrame",
            "BloodFXAssets", "BloodFXTint", "BloodFXPoolRegistry", "BloodFXDeathPool", "BloodFXWaitingPool", "BloodFXFootprints", "BloodFXNet",
        };

        private const string WirePrefix = "BloodFXWire";

        private static readonly string[] LastTypes = { "BloodFXFinisherGore", "BloodFXChuteRig", "BloodFXRpcStage" };

        private static readonly long SliceTicks = (long)(SliceMilliseconds * Stopwatch.Frequency / 1000d);
        private static readonly Action TickAction = Tick;

        private static bool _installed;
        private static Phase _phase;
        private static Queue<Type> _types;
        private static MethodBase[] _methods = Array.Empty<MethodBase>();
        private static int _methodIndex;
        private static int _compiled;
        private static int _typeCount;
        private static int _failed;
        private static int _frames;
        private static long _ticks;

        private enum Phase
        {
            Explicit,
            Enumerate,
            Compile,
            Done,
        }

        /// <summary>From <see cref="BloodFXGibPrewarm.Install"/>, once: the driver exists from the main menu.</summary>
        internal static void Install()
        {
            if (_installed)
                return;

            _installed = true;
            BloodFXRuntimeDriver.AddTick(TickAction);
        }

        private static void Tick()
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                switch (_phase)
                {
                    case Phase.Explicit:
                        WarmExplicit();
                        _phase = Phase.Enumerate;
                        break;
                    case Phase.Enumerate:
                        Enumerate();
                        _phase = Phase.Compile;
                        break;
                    default:
                        CompileSlice(start + SliceTicks);
                        break;
                }
            }
            catch (Exception e)
            {
                _phase = Phase.Done;
                BloodFXRuntimeDriver.RemoveTick(TickAction);
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Gib code warm stopped (" + e.GetType().Name + ": " + e.Message
                    + "); the first gib may hitch.");
                return;
            }

            _frames++;
            _ticks += Stopwatch.GetTimestamp() - start;
            if (_phase != Phase.Done)
                return;

            BloodFXRuntimeDriver.RemoveTick(TickAction);
            double milliseconds = _ticks * 1000d / Stopwatch.Frequency;
            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"gib code warm: compiled {_compiled} method(s) of {_typeCount} type(s), {_failed} failed, "
                + $"{milliseconds.ToString("0.0", CultureInfo.InvariantCulture)} ms over {_frames} frame(s).");
        }

        // ------------------------------------------------------------------ explicit warms

        /// <summary>
        /// What a type walk cannot reach: the lazy reflection of <see cref="BloodFXRpcStage"/> (a Harmony
        /// field-ref DynamicMethod, fail-open, needs no game state), the enum name caches the claim
        /// line reads, and one throwaway instance of each struct-instantiated generic the death path
        /// uses. Each is its own try/catch; a failure counts as one failed method.
        /// </summary>
        private static void WarmExplicit()
        {
            Guard(WarmRpcStage);
            Guard(WarmEnumNames);
            Guard(WarmPendingTags);
            Guard(WarmTransformIndex);
            Guard(WarmKeyedCollections);
        }

        private static void Guard(Action warm)
        {
            try
            {
                warm();
            }
            catch (Exception)
            {
                _failed++;
            }
        }

        private static void WarmRpcStage()
        {
            if (!BloodFXRpcStage.IsBound)
                _failed++;
        }

        // BloodFXGibNetwork.CauseName and BloodFXGibKinds.ConfigName: Mono builds an enum's name
        // table by reflection on first use.
        private static void WarmEnumNames()
        {
            default(CauseOfDeath).ToString();
            Enum.IsDefined(typeof(CauseOfDeath), 0);
            BloodFXGibKind.None.ToString();
        }

        // BloodFXGibPending.Tags: Dictionary<int, struct>, first instantiated by the KillPlayer prefix.
        private static void WarmPendingTags()
        {
            var tags = new Dictionary<int, BloodFXGibPendingSource>(4);
            tags[0] = new BloodFXGibPendingSource(string.Empty, BloodFXGibKind.None, 0, null, 1);
            if (!tags.ContainsKey(0) || !tags.TryGetValue(0, out BloodFXGibPendingSource taken) || taken.Token != 1)
                return;

            foreach (KeyValuePair<int, BloodFXGibPendingSource> tag in tags)
            {
                if (tag.Key != 0)
                    return;
            }

            tags.Remove(0);
        }

        // BloodFXGibPartialBody.Track: Dictionary<Transform, int>. A null key throws, so the key is
        // the driver's own transform; with no driver there is nothing to warm with.
        private static void WarmTransformIndex()
        {
            Transform key = BloodFXRuntimeDriver.Anchor;
            if (key == null)
                return;

            var indexOf = new Dictionary<Transform, int>(2);
            indexOf[key] = 1;
            indexOf.TryGetValue(key, out _);
            indexOf.Remove(key);
        }

        // Value-keyed collections the death path adds to: HashSet<int> and HashSet<long> (decal
        // surface repair, tint trace), Dictionary<int, float> and <int, double> (death and wound
        // timestamps), Dictionary<long, ref> and Dictionary<int, ref> (decal and rig tables).
        private static void WarmKeyedCollections()
        {
            var ints = new HashSet<int>();
            ints.Add(1);
            ints.Contains(1);
            ints.Remove(1);

            var longs = new HashSet<long>();
            longs.Add(1L);
            longs.Contains(1L);
            longs.Remove(1L);

            var floats = new Dictionary<int, float>(2);
            floats[1] = 1f;
            floats.TryGetValue(1, out _);
            floats.Remove(1);

            var doubles = new Dictionary<int, double>(2);
            doubles[1] = 1d;
            doubles.TryGetValue(1, out _);
            doubles.Remove(1);

            var byLong = new Dictionary<long, GameObject>(2);
            byLong[1L] = null;
            byLong.TryGetValue(1L, out _);
            byLong.Remove(1L);

            var byInt = new Dictionary<int, GameObject>(2);
            byInt[1] = null;
            byInt.TryGetValue(1, out _);
            byInt.Remove(1);
        }

        // ------------------------------------------------------------------ type walk

        /// <summary>One tick: every type of this assembly worth compiling, death-path order, nested types included.</summary>
        private static void Enumerate()
        {
            Type[] all;
            try
            {
                all = typeof(BloodFXGibCodeWarm).Assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException e)
            {
                // Types that did not load are not compiled; the rest still are.
                all = e.Types;
                _failed++;
            }

            int ranks = FirstTypes.Length + 1 + ThenTypes.Length + 1 + LastTypes.Length;
            var buckets = new List<Type>[ranks];
            for (int i = 0; i < all.Length; i++)
            {
                Type type = all[i];
                if (type == null || type.IsInterface || type.IsEnum || type.ContainsGenericParameters)
                    continue;

                int rank = Rank(type);
                if (rank < 0)
                    continue;

                (buckets[rank] ?? (buckets[rank] = new List<Type>())).Add(type);
            }

            _types = new Queue<Type>();
            for (int i = 0; i < buckets.Length; i++)
            {
                if (buckets[i] == null)
                    continue;

                for (int j = 0; j < buckets[i].Count; j++)
                    _types.Enqueue(buckets[i][j]);
            }
        }

        /// <summary>
        /// Compile order of <paramref name="type"/> by its outermost declaring type: the three patch
        /// classes, then BloodFXGib*, BloodFXDecal*, BloodFXHeadBody* and BloodFXHeadBurst*, then the
        /// director, wounds, decals, bones, frames, assets, tint, pools, the death and waiting pools, footprints
        /// and net, the BloodFXWire* family, and the finisher, chute and RPC stage. -1: not on the
        /// death path, not compiled.
        /// </summary>
        private static int Rank(Type type)
        {
            while (type.DeclaringType != null)
                type = type.DeclaringType;

            string name = type.Name;
            int rank = 0;
            for (int i = 0; i < FirstTypes.Length; i++, rank++)
            {
                if (name == FirstTypes[i])
                    return rank;
            }

            for (int i = 0; i < PrefixTypes.Length; i++)
            {
                if (name.StartsWith(PrefixTypes[i], StringComparison.Ordinal))
                    return rank;
            }

            rank++;
            for (int i = 0; i < ThenTypes.Length; i++, rank++)
            {
                if (name == ThenTypes[i])
                    return rank;
            }

            if (name.StartsWith(WirePrefix, StringComparison.Ordinal))
                return rank;

            rank++;
            for (int i = 0; i < LastTypes.Length; i++, rank++)
            {
                if (name == LastTypes[i])
                    return rank;
            }

            return -1;
        }

        // ------------------------------------------------------------------ compile

        /// <summary>Compiles until <paramref name="deadline"/>, but always at least one method; Done when the queue is empty.</summary>
        private static void CompileSlice(long deadline)
        {
            bool compiledOne = false;
            while (true)
            {
                if (_methodIndex < _methods.Length)
                {
                    Compile(_methods[_methodIndex++]);
                    compiledOne = true;
                }
                else if (_types.Count == 0)
                {
                    _methods = Array.Empty<MethodBase>();
                    _types = null;
                    _phase = Phase.Done;
                    return;
                }
                else
                {
                    _methods = MethodsOf(_types.Dequeue());
                    _methodIndex = 0;
                    _typeCount++;
                }

                if (compiledOne && Stopwatch.GetTimestamp() >= deadline)
                    return;
            }
        }

        private static void Compile(MethodBase method)
        {
            try
            {
                method.MethodHandle.GetFunctionPointer();
                _compiled++;
            }
            catch (Exception)
            {
                _failed++;
            }
        }

        private static MethodBase[] MethodsOf(Type type)
        {
            try
            {
                MethodInfo[] methods = type.GetMethods(DeclaredMethods);
                ConstructorInfo[] constructors = type.GetConstructors(DeclaredConstructors);
                var compilable = new List<MethodBase>(methods.Length + constructors.Length);
                for (int i = 0; i < methods.Length; i++)
                {
                    if (Compilable(methods[i]))
                        compilable.Add(methods[i]);
                }

                for (int i = 0; i < constructors.Length; i++)
                {
                    if (Compilable(constructors[i]))
                        compilable.Add(constructors[i]);
                }

                return compilable.ToArray();
            }
            catch (Exception)
            {
                _failed++;
                return Array.Empty<MethodBase>();
            }
        }

        private static bool Compilable(MethodBase method)
        {
            if (method.IsAbstract || method.ContainsGenericParameters)
                return false;

            if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
                return false;

            MethodImplAttributes impl = method.MethodImplementationFlags;
            return (impl & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0;
        }
    }
}
