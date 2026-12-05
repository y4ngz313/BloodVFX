using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// A creature wound's point and direction (#1439 W9-D1), in the space the caller states: a
    /// wound's pose in its anchor's local space, a slash's in world space. Plain floats so the
    /// regression project can link the books.
    /// </summary>
    internal readonly struct BloodFXCreatureWoundPose
    {
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;
        internal readonly float DirX;
        internal readonly float DirY;
        internal readonly float DirZ;

        internal BloodFXCreatureWoundPose(float x, float y, float z, float dirX, float dirY, float dirZ)
        {
            X = x;
            Y = y;
            Z = z;
            DirX = dirX;
            DirY = dirY;
            DirZ = dirZ;
        }

        /// <summary>A finite point and a finite direction that is not zero.</summary>
        internal bool IsValid =>
            Finite(X) && Finite(Y) && Finite(Z) && Finite(DirX) && Finite(DirY) && Finite(DirZ)
            && DirX * DirX + DirY * DirY + DirZ * DirZ > 1e-8f;

        private static bool Finite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }

    /// <summary>
    /// The plain rules behind <c>BloodFXCreatureBlood.PlaceCreatureBodyMark</c> and the wound scale
    /// (#1439 W9-D1): the creature mark size, its per-creature cap and the scale clamp. Plain BCL so
    /// the regression suite runs the real numbers.
    /// </summary>
    internal static class BloodFXCreatureMarkRule
    {
        /// <summary>Most body marks on one creature, whatever <c>Max Blood On Each Creature</c> allows.</summary>
        internal const int MaxPerCreature = 6;

        // Creature-sized: wider and deeper than the player finisher wound (0.28-0.42 m, 0.24 m deep),
        // because creature bones sit farther under a thicker, larger mesh.
        internal const float Radius = 0.3f;
        internal const float MinWidth = 0.32f;
        internal const float MaxWidth = 0.48f;
        internal const float Depth = 0.34f;
        internal const float FrontMargin = 0.04f;
        internal const float HeavyScale = 1.15f;

        internal const float MinScale = 0.25f;
        internal const float MaxScale = 4f;

        /// <summary>The mark cap: the config cap held to <see cref="MaxPerCreature"/>; 0 disables marks.</summary>
        internal static int Cap(int configCap)
        {
            if (configCap <= 0)
                return 0;

            return configCap < MaxPerCreature ? configCap : MaxPerCreature;
        }

        /// <summary>A consumer scale held to [<see cref="MinScale"/>, <see cref="MaxScale"/>]; NaN or infinite reads as 1.</summary>
        internal static float SanitizeScale(float scale)
        {
            if (float.IsNaN(scale) || float.IsInfinity(scale))
                return 1f;

            return scale < MinScale ? MinScale : (scale > MaxScale ? MaxScale : scale);
        }

        /// <summary>The last free slot gets the full heavy width, like the finisher's final wound.</summary>
        internal static bool IsFinal(int count, int cap)
        {
            return count >= cap - 1;
        }
    }

    /// <summary>
    /// What the wound book asks of the engine side (#1439 W9-D1). The Unity driver implements it
    /// over pooled wound graphs (the gush on the bone, its drip, its floor splash); the regression
    /// suite implements it over plain objects.
    /// </summary>
    internal interface IBloodFXWoundRig<TAnchor, TInstance, TTint>
        where TAnchor : class
        where TInstance : class
        where TTint : struct
    {
        /// <summary>A new parked instance (inactive, under the pool root, no tint); null when none can be made.</summary>
        TInstance Create();

        /// <summary>False once the instance is gone: the engine destroys a child with its anchor.</summary>
        bool IsUsable(TInstance instance);

        /// <summary>
        /// Parent <paramref name="instance"/> to <paramref name="anchor"/> at <paramref name="pose"/>
        /// (local, so it rides the bone from then on), size it by <paramref name="scale"/>, write
        /// <paramref name="tintStep"/> to every part, then activate it and play it from clean.
        /// </summary>
        void Attach(
            TInstance instance,
            TAnchor anchor,
            in BloodFXCreatureWoundPose pose,
            float scale,
            BloodFXRendererTintStep tintStep,
            in TTint tint);

        /// <summary>Fire the gush again from the top of its spurt (a pulse).</summary>
        void Replay(TInstance instance);

        /// <summary>Per frame for every open wound: keep the parts that do not ride the bone (the floor splash) under it.</summary>
        void Sustain(TInstance instance);

        /// <summary>
        /// Stop emitting and move under the pool root keeping the world pose, so the anchor dying
        /// before the last drops land cannot take the instance with it. Returns how many seconds
        /// its live particles still need at normal speed.
        /// </summary>
        float Release(TInstance instance);

        /// <summary>
        /// Set the play rate of every graph in the set (#1439 W11-B). The book raises it on release
        /// and sets it back to 1 before parking.
        /// </summary>
        void SetPlayRate(TInstance instance, float playRate);

        /// <summary>
        /// Stop and clear, move under the pool root, deactivate; <paramref name="clearBlock"/>
        /// removes the tint an earlier tinted wound left on its parts.
        /// </summary>
        void Park(TInstance instance, bool clearBlock);

        /// <summary>
        /// Destroy whatever is left of <paramref name="instance"/>: a parked instance the pool has no
        /// room for, or one its anchor took with it (the parts that never rode the bone remain).
        /// </summary>
        void Destroy(TInstance instance);
    }

    /// <summary>
    /// The open creature wounds on this machine (#1439 W9-D1) and their pooled wound sets (the gush
    /// on the bone, its drip, its floor splash). Keys, caps, far-first eviction, decal ranking and
    /// the idle timeout are the creature stream rules, kept by a
    /// <see cref="BloodFXCreatureStreamLedger{TSource}"/> of its own, so wound keys never collide
    /// with stream or finisher keys. On top of it the book owns the instance lifecycle: rent (an
    /// idle instance, else a new one), attach to the anchor, replay per pulse, release on end (the
    /// drops finish under the pool root), park after the fade and reuse. An instance whose anchor
    /// took part of it along is destroyed, never reused. Plain BCL: the regression suite drives it
    /// with plain objects.
    ///
    /// <para><b>Tint parity.</b> Each instance remembers whether its parts carry a tint. Attach
    /// writes only what <see cref="BloodFXTintRule.RendererStep"/> answers, and Park clears a tint,
    /// so an untinted wound on an instance that was never tinted writes nothing at all and an idle
    /// instance never carries a colour into the next wound.</para>
    /// </summary>
    internal sealed class BloodFXCreatureWoundBook<TAnchor, TInstance, TTint>
        where TAnchor : class
        where TInstance : class
        where TTint : struct
    {
        /// <summary>Most open wounds on one creature.</summary>
        internal const int PerCreature = 2;

        /// <summary>Most open wounds in total, all creatures together.</summary>
        internal const int Max = 8;

        /// <summary>How many of the wounds nearest the camera may place floor decals.</summary>
        internal const int DecalWounds = 4;

        /// <summary>Most parked instances kept for reuse; more are destroyed.</summary>
        internal const int MaxIdle = 2 * Max;

        internal const string ReasonInstanceDestroyed = "instance destroyed";

        private readonly IBloodFXWoundRig<TAnchor, TInstance, TTint> _rig;
        private readonly BloodFXCreatureStreamLedger<TAnchor> _ledger = new BloodFXCreatureStreamLedger<TAnchor>();
        private readonly List<Slot> _open = new List<Slot>(Max);
        private readonly List<Slot> _fading = new List<Slot>(Max);
        private readonly List<Slot> _idle = new List<Slot>(MaxIdle);
        private readonly List<BloodFXCreatureStreamEnded> _scratch = new List<BloodFXCreatureStreamEnded>(Max);

        internal BloodFXCreatureWoundBook(IBloodFXWoundRig<TAnchor, TInstance, TTint> rig)
        {
            _rig = rig ?? throw new ArgumentNullException(nameof(rig));
        }

        /// <summary>The wound settings: the stream switches with the wound caps.</summary>
        internal static BloodFXCreatureStreamSettings Settings(bool enabled)
        {
            return new BloodFXCreatureStreamSettings(enabled, PerCreature, Max, DecalWounds, 1f);
        }

        internal int OpenCount => _open.Count;

        internal int FadingCount => _fading.Count;

        internal int IdleCount => _idle.Count;

        internal int OpenFor(int creatureId) => _ledger.CountFor(creatureId);

        internal bool IsOpen(int key) => IndexOf(key) >= 0;

        /// <summary>
        /// Open (or restart) the wound owned by <paramref name="key"/>. The gates and caps are the
        /// ledger's, in its order. Wounds the ledger closed to make room are released and listed in
        /// <paramref name="ended"/>. False with <see cref="BloodFXCreatureStreamRefusal.Unavailable"/>
        /// when no instance could be made.
        /// </summary>
        internal bool TryBegin(
            int key,
            int creatureId,
            TAnchor anchor,
            bool anchorAlive,
            in BloodFXCreatureWoundPose pose,
            float viewerDistance,
            double now,
            in BloodFXCreatureStreamSettings settings,
            bool available,
            float scale,
            in TTint tint,
            bool tinted,
            string label,
            List<BloodFXCreatureStreamEnded> ended,
            out BloodFXCreatureStreamRefusal refusal)
        {
            _scratch.Clear();
            bool opened = _ledger.TryBegin(
                key,
                creatureId,
                anchor,
                anchorAlive && anchor != null,
                pose.IsValid,
                viewerDistance,
                now,
                in settings,
                available,
                _scratch,
                out refusal);
            ReleaseEnded(now, ended);
            if (!opened)
                return false;

            Slot slot = Rent();
            if (slot == null)
            {
                _ledger.End(key);
                refusal = BloodFXCreatureStreamRefusal.Unavailable;
                return false;
            }

            BloodFXRendererTintStep step = BloodFXTintRule.RendererStep(tinted, slot.BlockSet);
            try
            {
                _rig.Attach(slot.Instance, anchor, in pose, scale, step, in tint);
            }
            catch
            {
                // The ledger admitted it; take it back out and park the instance it half set up.
                _ledger.End(key);
                slot.BlockSet |= step == BloodFXRendererTintStep.Apply;
                Park(slot);
                throw;
            }

            if (step == BloodFXRendererTintStep.Apply)
                slot.BlockSet = true;
            else if (step == BloodFXRendererTintStep.Clear)
                slot.BlockSet = false;

            slot.Key = key;
            slot.Label = label;
            slot.Tint = tint;
            slot.Beats = 0;
            slot.Decals = 0;
            _open.Add(slot);
            return true;
        }

        /// <summary>
        /// One pulse of the wound owned by <paramref name="key"/>: a keep-alive, a jet replay at the
        /// pulse's clamped intensity and the ledger's decal decision. False when none is open.
        /// </summary>
        internal bool TryPulse(
            int key,
            float intensity,
            double now,
            double decalRoll,
            bool viewerInRange,
            in BloodFXCreatureStreamSettings settings,
            out BloodFXCreatureStreamBeat beat)
        {
            int index = IndexOf(key);
            if (index < 0 || !_ledger.TryPulse(key, intensity, now, decalRoll, viewerInRange, in settings, out beat))
            {
                beat = default;
                return false;
            }

            Slot slot = _open[index];
            slot.Beats++;
            if (_rig.IsUsable(slot.Instance))
                _rig.Replay(slot.Instance);
            return true;
        }

        /// <summary>Close the wound owned by <paramref name="key"/>; false when none was open.</summary>
        internal bool End(int key, double now)
        {
            int index = IndexOf(key);
            if (index < 0)
                return false;

            Slot slot = _open[index];
            _open.RemoveAt(index);
            _ledger.End(key);
            Release(slot, now);
            return true;
        }

        /// <summary>
        /// Per frame: close wounds whose anchor died or that went unpulsed for the idle timeout, and
        /// whose instance something destroyed; park released instances whose drops have finished.
        /// </summary>
        internal void Tick(double now, Func<TAnchor, bool> anchorAlive, List<BloodFXCreatureStreamEnded> ended)
        {
            _scratch.Clear();
            _ledger.Tick(now, anchorAlive, _scratch);
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Slot slot = _open[i];
                if (_rig.IsUsable(slot.Instance))
                    continue;

                // Its anchor took it along: free the slot and destroy what did not ride the bone.
                _open.RemoveAt(i);
                _rig.Destroy(slot.Instance);
                if (_ledger.End(slot.Key))
                    ended?.Add(new BloodFXCreatureStreamEnded(slot.Key, ReasonInstanceDestroyed));
            }

            ReleaseEnded(now, ended);

            for (int i = 0; i < _open.Count; i++)
                _rig.Sustain(_open[i].Instance);

            for (int i = _fading.Count - 1; i >= 0; i--)
            {
                Slot slot = _fading[i];
                if (now < slot.ParkAt)
                    continue;

                _fading.RemoveAt(i);
                Park(slot);
            }
        }

        /// <summary>Record the latest viewer distance of every open wound, for decal ranking and eviction.</summary>
        internal void UpdateDistances(Func<TInstance, float> viewerDistance)
        {
            for (int i = 0; i < _open.Count; i++)
            {
                Slot slot = _open[i];
                if (_rig.IsUsable(slot.Instance))
                    _ledger.UpdateDistance(slot.Key, viewerDistance(slot.Instance));
            }
        }

        /// <summary>Record one wound's viewer distance.</summary>
        internal void UpdateDistance(int key, float viewerDistance)
        {
            _ledger.UpdateDistance(key, viewerDistance);
        }

        /// <summary>The open wound's instance and tint; false when no wound with that key is open.</summary>
        internal bool TryGetOpen(int key, out TInstance instance, out TTint tint)
        {
            int index = IndexOf(key);
            if (index < 0)
            {
                instance = null;
                tint = default;
                return false;
            }

            instance = _open[index].Instance;
            tint = _open[index].Tint;
            return true;
        }

        /// <summary>Count decals one pulse of the wound placed, for its end trace.</summary>
        internal void CountDecals(int key, int placed)
        {
            int index = IndexOf(key);
            if (index >= 0)
                _open[index].Decals += placed;
        }

        /// <summary>The open wound's label, pulses and decals, for its end trace.</summary>
        internal bool TryDescribe(int key, out string label, out int beats, out int decals)
        {
            int index = IndexOf(key);
            if (index < 0)
            {
                label = null;
                beats = 0;
                decals = 0;
                return false;
            }

            Slot slot = _open[index];
            label = slot.Label;
            beats = slot.Beats;
            decals = slot.Decals;
            return true;
        }

        /// <summary>
        /// Round reset or plugin teardown: every wound, open or finishing, is parked now, each open
        /// one listed in <paramref name="ended"/> with <paramref name="reason"/>.
        /// </summary>
        internal void ClearAll(string reason, List<BloodFXCreatureStreamEnded> ended)
        {
            _ledger.ClearAll(reason, ended);
            for (int i = 0; i < _open.Count; i++)
                Park(_open[i]);
            _open.Clear();

            for (int i = 0; i < _fading.Count; i++)
                Park(_fading[i]);
            _fading.Clear();
        }

        /// <summary>
        /// Take <paramref name="instance"/>, made outside the book and never attached (the round-start
        /// prewarm's, #1439 W10-1), into the idle pool through the same park as a returned set, so the
        /// next wound rents it instead of making one. False, with the instance destroyed, when it is
        /// gone or the pool already holds <see cref="MaxIdle"/>.
        /// </summary>
        internal bool Adopt(TInstance instance)
        {
            if (instance == null)
                return false;

            int idle = _idle.Count;
            Park(new Slot { Instance = instance });
            return _idle.Count > idle;
        }

        private int IndexOf(int key)
        {
            for (int i = 0; i < _open.Count; i++)
            {
                if (_open[i].Key == key)
                    return i;
            }

            return -1;
        }

        private Slot Rent()
        {
            while (_idle.Count > 0)
            {
                Slot slot = _idle[_idle.Count - 1];
                _idle.RemoveAt(_idle.Count - 1);
                if (_rig.IsUsable(slot.Instance))
                    return slot;

                _rig.Destroy(slot.Instance);
            }

            TInstance created = _rig.Create();
            return created == null ? null : new Slot { Instance = created };
        }

        /// <summary>Release the instances of wounds the ledger closed (restart, eviction, tick).</summary>
        private void ReleaseEnded(double now, List<BloodFXCreatureStreamEnded> ended)
        {
            for (int i = 0; i < _scratch.Count; i++)
            {
                BloodFXCreatureStreamEnded closed = _scratch[i];
                ended?.Add(closed);
                int index = IndexOf(closed.Key);
                if (index < 0)
                    continue;

                Slot slot = _open[index];
                _open.RemoveAt(index);
                Release(slot, now);
            }

            _scratch.Clear();
        }

        private void Release(Slot slot, double now)
        {
            // An instance its anchor took along is destroyed; the pool makes a new one.
            if (!_rig.IsUsable(slot.Instance))
            {
                _rig.Destroy(slot.Instance);
                return;
            }

            float seconds = _rig.Release(slot.Instance);
            if (!(seconds > 0f))
                seconds = 0f;

            // Live particles play fast enough to finish within EndDrainSeconds (0.5 s); the set parks
            // at EndFadeSeconds (0.6 s) at the latest (#1439 W11-B).
            float playRate = BloodFXCreatureStreamLedger.EndPlayRate(seconds);
            _rig.SetPlayRate(slot.Instance, playRate);
            slot.ParkAt = now + Math.Min(seconds, BloodFXCreatureStreamLedger.EndFadeSeconds);
            _fading.Add(slot);
        }

        private void Park(Slot slot)
        {
            if (!_rig.IsUsable(slot.Instance))
            {
                _rig.Destroy(slot.Instance);
                return;
            }

            // A released set played fast; the next wound plays at normal speed.
            _rig.SetPlayRate(slot.Instance, 1f);
            _rig.Park(slot.Instance, slot.BlockSet);
            slot.BlockSet = false;
            slot.Label = null;
            slot.Tint = default;
            if (_idle.Count < MaxIdle)
                _idle.Add(slot);
            else
                _rig.Destroy(slot.Instance);
        }

        private sealed class Slot
        {
            internal TInstance Instance;
            internal bool BlockSet;
            internal int Key;
            internal string Label;
            internal TTint Tint;
            internal int Beats;
            internal int Decals;
            internal double ParkAt;
        }
    }
}
