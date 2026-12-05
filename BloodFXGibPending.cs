using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Who is about to kill a victim this machine owns, as tagged just before the kill.</summary>
    internal readonly struct BloodFXGibPendingSource
    {
        /// <summary>The source key (a <see cref="BloodFXGibSourceTable"/> key or a creature mod's key).</summary>
        internal readonly string SourceKey;

        /// <summary>
        /// The kind <c>BloodFXGibApi.RequestGib</c> asked for (#1702: a Policy.v5 source allowance
        /// resolves to it); None for a vanilla killer's tag, whose source rule names its kind, and
        /// for a request refused because its source allowance is Off, which that allowance keeps
        /// vanilla.
        /// </summary>
        internal readonly BloodFXGibKind RequestedKind;

        /// <summary>The frame the tag was set (<c>Time.frameCount</c>).</summary>
        internal readonly int Frame;

        /// <summary>The killer object (the EnemyAI or trap), or null when the caller named none.</summary>
        internal readonly object Killer;

        /// <summary>Identifies this tag, never 0, so a finalizer clears only the tag it set.</summary>
        internal readonly int Token;

        internal BloodFXGibPendingSource(string sourceKey, BloodFXGibKind requestedKind, int frame, object killer, int token)
        {
            SourceKey = sourceKey ?? string.Empty;
            RequestedKind = requestedKind;
            Frame = frame;
            Killer = killer;
            Token = token;
        }
    }

    /// <summary>
    /// The pending gib sources (#1414), one tag per victim slot (<c>(int)playerClientId</c>): set by
    /// a killer's Harmony prefix (or the creature API) right before it kills a victim this machine
    /// owns (its local player or, on the host, a debug dummy, y4ngz313/Y4NGZPerformance#48), taken
    /// by that victim's own KillPlayer prefix. Plain BCL; main thread only.
    ///
    /// <para>A new tag replaces only its own slot's tag, and a KillPlayer takes only its own
    /// slot's, so a tag set for a debug dummy can never be taken by the host player's death and
    /// vice versa, even when both die in one frame. A tag is valid for <see cref="MaxFrameAge"/>
    /// frame after the frame it was set, and <see cref="TryConsume"/> always clears the slot it
    /// reads, so a tag can never leak into a later, unrelated death. The vanilla killer tags are
    /// cleared again by their finalizers when the patched call returns.</para>
    /// </summary>
    internal static class BloodFXGibPending
    {
        /// <summary>Frames a tag stays valid after the frame it was set in.</summary>
        internal const int MaxFrameAge = 1;

        private static readonly Dictionary<int, BloodFXGibPendingSource> Tags = new Dictionary<int, BloodFXGibPendingSource>(4);
        private static int _lastToken;

        /// <summary>Any slot has a tag.</summary>
        internal static bool HasPending => Tags.Count > 0;

        /// <summary><paramref name="slot"/> has a tag.</summary>
        internal static bool HasPendingFor(int slot)
        {
            return Tags.ContainsKey(slot);
        }

        /// <summary>
        /// Tags <paramref name="slot"/>'s next death with a source and the kind it asked for (None
        /// for a vanilla killer), replacing only that slot's tag. Returns the tag's token: unique in
        /// the process, never 0.
        /// </summary>
        internal static int Set(int slot, string sourceKey, BloodFXGibKind requestedKind, int frame, object killer)
        {
            int token = unchecked(_lastToken + 1);
            if (token == 0)
                token = 1;

            _lastToken = token;
            Tags[slot] = new BloodFXGibPendingSource(sourceKey, requestedKind, frame, killer, token);
            return token;
        }

        /// <summary>
        /// Takes <paramref name="slot"/>'s tag and clears it, whatever its age; other slots keep
        /// theirs. True when one was set and 0 &lt;= <paramref name="frame"/> - its frame &lt;=
        /// <see cref="MaxFrameAge"/>.
        /// </summary>
        internal static bool TryConsume(int slot, int frame, out BloodFXGibPendingSource pending)
        {
            if (!Tags.TryGetValue(slot, out BloodFXGibPendingSource taken))
            {
                pending = default;
                return false;
            }

            Tags.Remove(slot);
            int age = unchecked(frame - taken.Frame);
            if (age < 0 || age > MaxFrameAge)
            {
                pending = default;
                return false;
            }

            pending = taken;
            return true;
        }

        /// <summary>Clears the one tag <paramref name="token"/> names, in whatever slot; 0 clears nothing.</summary>
        internal static void ClearIf(int token)
        {
            if (token == 0 || Tags.Count == 0)
                return;

            bool found = false;
            int slot = 0;
            foreach (KeyValuePair<int, BloodFXGibPendingSource> tag in Tags)
            {
                if (tag.Value.Token == token)
                {
                    slot = tag.Key;
                    found = true;
                    break;
                }
            }

            // Removed after the loop: a Dictionary may not change while it is enumerated.
            if (found)
                Tags.Remove(slot);
        }

        /// <summary>Clears every slot's tag.</summary>
        internal static void Clear()
        {
            Tags.Clear();
        }
    }
}
