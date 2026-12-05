using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Tells other mods where BloodVFX just drew gore near this machine's camera (#1789), so a mod
    /// can react to it without BloodVFX knowing who listens. Y4NGZUI uses it to splash blood on the
    /// local player's visor.
    ///
    /// <para><b>Contract.</b> Six public static methods with distinct names and no overloads,
    /// taking and passing only <c>System.Action</c>, <c>UnityEngine.Vector3</c>,
    /// <c>UnityEngine.Color</c>, <c>float</c> and <c>bool</c>, so another plugin can bind them by
    /// reflection with an exact signature and keep working when BloodVFX is absent. They form
    /// three pairs, one per listener kind: <c>Subscribe</c> and <c>Unsubscribe</c> take
    /// <c>Action&lt;Vector3, Vector3, float&gt;</c>; <c>SubscribeWithGibFlag</c> and
    /// <c>UnsubscribeWithGibFlag</c> take <c>Action&lt;Vector3, Vector3, float, bool&gt;</c>;
    /// <c>SubscribeWithTint</c> and <c>UnsubscribeWithTint</c> take
    /// <c>Action&lt;Vector3, Vector3, float, bool, Color&gt;</c>, for example
    /// <c>GetMethod("SubscribeWithTint", new[] { typeof(Action&lt;Vector3, Vector3, float, bool, Color&gt;) })</c>.
    /// A listener gets the burst's world origin, its direction (unit length, or exactly zero when
    /// the burst has none) and its weight from 0 to 1 (0.35 small, 0.6 medium, 1 heavy). A flagged
    /// or tinted listener also gets <c>isGib</c>: true for the bursts of a gib death (the Full or
    /// Spill burst, the Split waist spurt and the Partial or Tear limb spurts), false for every
    /// other burst. A tinted listener also gets the creature blood tint the burst is drawn with,
    /// unchanged: what pure red becomes (<c>BloodFXTintRule</c>), where an alpha of 0 or less
    /// means the authored red. Every listener of all three kinds receives every burst, so a
    /// listener bound to an older pair (a BloodVFX without the newer pair) keeps working and simply
    /// gets fewer values. It is raised once per blood burst that passed BloodVFX's viewer-distance
    /// gate, on each machine for that machine's own camera, with no network traffic. It is called
    /// on the main thread from inside the burst, so keep listeners cheap. A listener that throws
    /// is logged once per subscription and stays subscribed; it never stops the burst or the other
    /// listeners.</para>
    /// </summary>
    public static class BloodFXGoreSignal
    {
        // A direction this short has no heading; the director uses the same floor.
        private const float ZeroDirectionSqr = 0.0001f;

        private static readonly object Gate = new object();

        // Copy-on-write: the (un)subscribe methods replace the array, Raise reads it once. A
        // listener that (un)subscribes during a raise changes the next raise, not this one.
        private static volatile Action<Vector3, Vector3, float>[] _listeners = Array.Empty<Action<Vector3, Vector3, float>>();
        private static volatile Action<Vector3, Vector3, float, bool>[] _flagListeners = Array.Empty<Action<Vector3, Vector3, float, bool>>();
        private static volatile Action<Vector3, Vector3, float, bool, Color>[] _tintListeners = Array.Empty<Action<Vector3, Vector3, float, bool, Color>>();

        // Listeners already warned about, so each logs one fault per subscription; dropped when
        // the listener unsubscribes. Holds all three kinds. Guarded by Gate.
        private static HashSet<Delegate> _warned;

        /// <summary>
        /// Where a faulting listener's one warning goes. BloodFXBootstrap forwards it to the plugin
        /// log; tests install their own. Null drops the warning.
        /// </summary>
        internal static Action<string> WarningSink;

        /// <summary>
        /// Starts calling <paramref name="listener"/> for each nearby gore burst on this machine.
        /// A null listener, or one already subscribed, changes nothing.
        /// </summary>
        /// <param name="listener">Gets the world origin, the unit or zero direction, and the 0..1 weight.</param>
        public static void Subscribe(Action<Vector3, Vector3, float> listener)
        {
            if (listener == null)
                return;

            lock (Gate)
            {
                Action<Vector3, Vector3, float>[] current = _listeners;
                if (Array.IndexOf(current, listener) >= 0)
                    return;

                var next = new Action<Vector3, Vector3, float>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = listener;
                _listeners = next;
            }
        }

        /// <summary>
        /// Stops calling <paramref name="listener"/>. A null listener, or one not subscribed,
        /// changes nothing.
        /// </summary>
        /// <param name="listener">The delegate passed to <see cref="Subscribe"/>, or an equal one.</param>
        public static void Unsubscribe(Action<Vector3, Vector3, float> listener)
        {
            if (listener == null)
                return;

            lock (Gate)
            {
                Action<Vector3, Vector3, float>[] current = _listeners;
                int index = Array.IndexOf(current, listener);
                if (index < 0)
                    return;

                var next = new Action<Vector3, Vector3, float>[current.Length - 1];
                Array.Copy(current, 0, next, 0, index);
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                _listeners = next;
                _warned?.Remove(listener);
            }
        }

        /// <summary>
        /// Like <see cref="Subscribe"/>, and the listener also learns whether each burst belongs to
        /// a gib death (#1863). A null listener, or one already subscribed, changes nothing.
        /// </summary>
        /// <param name="listener">Gets the world origin, the unit or zero direction, the 0..1 weight, and <c>isGib</c>.</param>
        public static void SubscribeWithGibFlag(Action<Vector3, Vector3, float, bool> listener)
        {
            if (listener == null)
                return;

            lock (Gate)
            {
                Action<Vector3, Vector3, float, bool>[] current = _flagListeners;
                if (Array.IndexOf(current, listener) >= 0)
                    return;

                var next = new Action<Vector3, Vector3, float, bool>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = listener;
                _flagListeners = next;
            }
        }

        /// <summary>
        /// Stops calling <paramref name="listener"/>. A null listener, or one not subscribed,
        /// changes nothing.
        /// </summary>
        /// <param name="listener">The delegate passed to <see cref="SubscribeWithGibFlag"/>, or an equal one.</param>
        public static void UnsubscribeWithGibFlag(Action<Vector3, Vector3, float, bool> listener)
        {
            if (listener == null)
                return;

            lock (Gate)
            {
                Action<Vector3, Vector3, float, bool>[] current = _flagListeners;
                int index = Array.IndexOf(current, listener);
                if (index < 0)
                    return;

                var next = new Action<Vector3, Vector3, float, bool>[current.Length - 1];
                Array.Copy(current, 0, next, 0, index);
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                _flagListeners = next;
                _warned?.Remove(listener);
            }
        }

        /// <summary>
        /// Like <see cref="SubscribeWithGibFlag"/>, and the listener also gets the creature blood
        /// tint each burst is drawn with, unchanged (alpha 0 or less: the authored red). A null
        /// listener, or one already subscribed, changes nothing.
        /// </summary>
        /// <param name="listener">Gets the world origin, the unit or zero direction, the 0..1 weight, <c>isGib</c> and the tint.</param>
        public static void SubscribeWithTint(Action<Vector3, Vector3, float, bool, Color> listener)
        {
            if (listener == null)
                return;

            lock (Gate)
            {
                Action<Vector3, Vector3, float, bool, Color>[] current = _tintListeners;
                if (Array.IndexOf(current, listener) >= 0)
                    return;

                var next = new Action<Vector3, Vector3, float, bool, Color>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = listener;
                _tintListeners = next;
            }
        }

        /// <summary>
        /// Stops calling <paramref name="listener"/>. A null listener, or one not subscribed,
        /// changes nothing.
        /// </summary>
        /// <param name="listener">The delegate passed to <see cref="SubscribeWithTint"/>, or an equal one.</param>
        public static void UnsubscribeWithTint(Action<Vector3, Vector3, float, bool, Color> listener)
        {
            if (listener == null)
                return;

            lock (Gate)
            {
                Action<Vector3, Vector3, float, bool, Color>[] current = _tintListeners;
                int index = Array.IndexOf(current, listener);
                if (index < 0)
                    return;

                var next = new Action<Vector3, Vector3, float, bool, Color>[current.Length - 1];
                Array.Copy(current, 0, next, 0, index);
                Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                _tintListeners = next;
                _warned?.Remove(listener);
            }
        }

        /// <summary>
        /// One nearby gore burst. Called by <c>BloodFXDirector</c> on the main thread, after the
        /// burst passed the viewer-distance gate. Allocates nothing unless a listener faults.
        /// </summary>
        /// <param name="origin">The burst's world position.</param>
        /// <param name="direction">The burst's heading; normalized here, or zero when it has none.</param>
        /// <param name="weight">How heavy the burst is; clamped here to 0..1.</param>
        /// <param name="isGib">True for a burst of a gib death; only flagged and tinted listeners see it.</param>
        /// <param name="tint">The creature blood tint the burst is drawn with, passed on unchanged (alpha 0 or less: the authored red); only tinted listeners see it.</param>
        internal static void Raise(Vector3 origin, Vector3 direction, float weight, bool isGib, Color tint)
        {
            Action<Vector3, Vector3, float>[] listeners = _listeners;
            Action<Vector3, Vector3, float, bool>[] flagListeners = _flagListeners;
            Action<Vector3, Vector3, float, bool, Color>[] tintListeners = _tintListeners;
            if (listeners.Length == 0 && flagListeners.Length == 0 && tintListeners.Length == 0)
                return;

            Vector3 heading = direction.sqrMagnitude <= ZeroDirectionSqr ? Vector3.zero : direction.normalized;
            float clamped = weight > 0f ? Math.Min(weight, 1f) : 0f;
            for (int i = 0; i < listeners.Length; i++)
            {
                Action<Vector3, Vector3, float> listener = listeners[i];
                try
                {
                    listener(origin, heading, clamped);
                }
                catch (Exception exception)
                {
                    WarnOnce(listener, exception);
                }
            }

            for (int i = 0; i < flagListeners.Length; i++)
            {
                Action<Vector3, Vector3, float, bool> listener = flagListeners[i];
                try
                {
                    listener(origin, heading, clamped, isGib);
                }
                catch (Exception exception)
                {
                    WarnOnce(listener, exception);
                }
            }

            for (int i = 0; i < tintListeners.Length; i++)
            {
                Action<Vector3, Vector3, float, bool, Color> listener = tintListeners[i];
                try
                {
                    listener(origin, heading, clamped, isGib, tint);
                }
                catch (Exception exception)
                {
                    WarnOnce(listener, exception);
                }
            }
        }

        /// <summary>
        /// The first fault of <paramref name="listener"/> while it is subscribed logs one warning
        /// naming the listener's assembly; later faults log nothing until it unsubscribes. The
        /// subscription is kept.
        /// </summary>
        private static void WarnOnce(Delegate listener, Exception exception)
        {
            lock (Gate)
            {
                // A listener that unsubscribed mid-raise still faults once for this raise; it is
                // logged but not recorded, or it would stay in the set forever.
                if (Array.IndexOf((Array)_listeners, listener) >= 0
                    || Array.IndexOf((Array)_flagListeners, listener) >= 0
                    || Array.IndexOf((Array)_tintListeners, listener) >= 0)
                {
                    if (_warned == null)
                        _warned = new HashSet<Delegate>();
                    if (!_warned.Add(listener))
                        return;
                }
            }

            Action<string> sink = WarningSink;
            if (sink == null)
                return;

            try
            {
                string owner = listener.Method.DeclaringType?.Assembly.GetName().Name ?? "an unknown assembly";
                sink("[Y4NGZCompany.BloodFX] A BloodFXGoreSignal listener from " + owner + " threw "
                    + exception.GetType().Name + ": " + exception.Message
                    + "; it stays subscribed and its later faults are not logged.");
            }
            catch (Exception)
            {
                // A failing log must not stop the burst or the next listener.
            }
        }
    }
}
