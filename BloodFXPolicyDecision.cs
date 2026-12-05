using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Why gib deaths are or are not allowed. Logged by the host with every new epoch.</summary>
    internal enum BloodFXGibVerdict
    {
        Allowed,

        /// <summary>Host config "Blood Effects Enabled" is off or "Gore Deaths" is Off.</summary>
        HostConfigOff,

        /// <summary>The host did not load a complete gib kit.</summary>
        HostMissingAssets,

        /// <summary>A connected client has not announced.</summary>
        PeerSilent,

        /// <summary>A connected client announced another protocol.</summary>
        PeerProtocolMismatch,

        /// <summary>A connected client announced protocol 1 without the gib kit.</summary>
        PeerMissingGibAssets,

        /// <summary>A connected client runs an older BloodFX without gib rules (no GibRules capability, #1414).</summary>
        PeerMissingGibRules
    }

    /// <summary>The host-local facts the policy is decided from.</summary>
    internal readonly struct BloodFXPolicyInputs
    {
        internal readonly bool GibDeathsEnabled;
        internal readonly bool HostHasGibAssets;
        internal readonly bool FootprintsEnabled;
        internal readonly uint CauseMask;
        internal readonly float GibPieceLifetimeSeconds;

        /// <summary>The host's gib rules (#1414); every issued policy carries them.</summary>
        internal readonly BloodFXGibRules Rules;

        /// <summary>
        /// The host's impact tear rules (#1571 Track B), <see cref="BloodFXGibImpactRules.Off"/>
        /// when the host itself cannot show them. Every issued policy carries the decided ones.
        /// </summary>
        internal readonly BloodFXGibImpactRules Impact;

        /// <summary>
        /// The host's source allowances (#1702, Policy.v5). An issued policy carries them when
        /// there is any; none (the default) issues a policy with Policy.v4 content.
        /// </summary>
        internal readonly BloodFXGibSourceAllowances Allowances;

        internal BloodFXPolicyInputs(
            bool gibDeathsEnabled,
            bool hostHasGibAssets,
            bool footprintsEnabled,
            uint causeMask,
            float gibPieceLifetimeSeconds,
            in BloodFXGibRules rules,
            in BloodFXGibImpactRules impact = default,
            in BloodFXGibSourceAllowances allowances = default)
        {
            GibDeathsEnabled = gibDeathsEnabled;
            HostHasGibAssets = hostHasGibAssets;
            FootprintsEnabled = footprintsEnabled;
            CauseMask = causeMask;
            GibPieceLifetimeSeconds = gibPieceLifetimeSeconds;
            Rules = rules;
            Impact = impact;
            Allowances = allowances;
        }
    }

    /// <summary>
    /// The host-authoritative policy decision (#1301). Plain BCL.
    ///
    /// <para>Gib deaths remove the body on every peer, which is gameplay, so they are allowed only
    /// when every connected non-host client can show what replaces it: host config on, host has
    /// the gib kit, and EVERY connected client announced protocol 1 with the Gib bit and the
    /// GibRules bit (#1414: it decides deaths by the same rules). Silence is not consent: a client
    /// that has not announced (vanilla, BloodVFX 1.0.0, BloodFX disabled, still loading) keeps gibs
    /// off. Footprint relay is cosmetic and filtered per recipient, so it follows the host's own
    /// setting alone.</para>
    ///
    /// <para>Impact tears (#1571 Track B) take limbs off every peer's corpse, so they follow the
    /// same rule one step further: on only while gibs are allowed and every connected client also
    /// announced <see cref="BloodFXFeatures.GibImpactTear"/>; otherwise the policy carries
    /// <see cref="BloodFXGibImpactRules.Off"/>.</para>
    ///
    /// <para>Source allowances (#1702) need no lobby-wide gate: the host judges each claim
    /// against one only when its sender announced <see cref="BloodFXFeatures.GibSourceAllowances"/>,
    /// and an older peer's claim keeps its legacy rule, so the policy carries the host's own. The
    /// head crush row is Off while 'Limbs That Can Come Off' lacks the head
    /// (<see cref="BloodFXGibSourceAllowances.WithinLimbs"/>).</para>
    /// </summary>
    internal static class BloodFXPolicyDecision
    {
        /// <summary>The policy the inputs and peers call for, with epoch 0 (the authority stamps it).</summary>
        internal static BloodFXPolicy Decide(
            in BloodFXPolicyInputs inputs, BloodFXCapabilityRegistry peers, out BloodFXGibVerdict verdict)
        {
            verdict = DecideGib(inputs, peers);
            var policy = new BloodFXPolicy(
                0u,
                verdict == BloodFXGibVerdict.Allowed,
                inputs.FootprintsEnabled,
                inputs.CauseMask,
                inputs.GibPieceLifetimeSeconds,
                inputs.Rules);
            BloodFXPolicy decided = policy.WithImpact(DecideImpact(inputs, verdict, peers));
            return inputs.Allowances.Count > 0 ? decided.WithAllowances(inputs.Allowances.WithinLimbs(inputs.Rules.PartialLimbs)) : decided;
        }

        /// <summary>
        /// The impact tear rules a policy decided as <paramref name="verdict"/> carries: the host's
        /// own when gibs are allowed, they are on, and no connected client lacks
        /// <see cref="BloodFXFeatures.GibImpactTear"/>; <see cref="BloodFXGibImpactRules.Off"/> otherwise.
        /// </summary>
        internal static BloodFXGibImpactRules DecideImpact(
            in BloodFXPolicyInputs inputs, BloodFXGibVerdict verdict, BloodFXCapabilityRegistry peers)
        {
            if (verdict != BloodFXGibVerdict.Allowed || !inputs.Impact.IsOn)
                return BloodFXGibImpactRules.Off;

            return peers.FindFeatureGap(BloodFXFeatures.GibImpactTear, out _) ? BloodFXGibImpactRules.Off : inputs.Impact;
        }

        private static BloodFXGibVerdict DecideGib(in BloodFXPolicyInputs inputs, BloodFXCapabilityRegistry peers)
        {
            if (!inputs.GibDeathsEnabled)
                return BloodFXGibVerdict.HostConfigOff;

            if (!inputs.HostHasGibAssets)
                return BloodFXGibVerdict.HostMissingAssets;

            switch (peers.FindGap(BloodFXCapabilities.Gib, out _))
            {
                case BloodFXPeerGap.Silent:
                    return BloodFXGibVerdict.PeerSilent;
                case BloodFXPeerGap.ProtocolMismatch:
                    return BloodFXGibVerdict.PeerProtocolMismatch;
                case BloodFXPeerGap.MissingCapability:
                    return BloodFXGibVerdict.PeerMissingGibAssets;
            }

            // Every peer is announced, on protocol 1 and has the kit; one that cannot read the
            // rules would decide its own deaths without them.
            return peers.FindGap(BloodFXCapabilities.GibRules, out _) == BloodFXPeerGap.None
                ? BloodFXGibVerdict.Allowed
                : BloodFXGibVerdict.PeerMissingGibRules;
        }
    }

    /// <summary>
    /// The host's issued policy and its epoch (#1301). Plain BCL.
    ///
    /// <para>A new epoch is issued only when the decided content differs from the current policy
    /// (or nothing was issued yet this session), so repeated recomputes with unchanged inputs never
    /// churn the epoch or re-broadcast. A joiner therefore revokes with a new epoch only when it
    /// actually turns gibs off.</para>
    ///
    /// <para>The last <see cref="IssuedHistory"/> issued policies are kept (#1414), so the host can
    /// check a claim against the rules of the epoch the victim decided under.</para>
    /// </summary>
    internal sealed class BloodFXPolicyAuthority
    {
        /// <summary>
        /// How many issued policies <see cref="TryGetIssued"/> remembers, the current one included.
        /// A round end issues two epochs and so does a join, so a claim in flight survives several.
        /// </summary>
        internal const int IssuedHistory = 16;

        private readonly BloodFXPolicy[] _history = new BloodFXPolicy[IssuedHistory];
        private int _historyCount;
        private int _historyNext;
        private BloodFXPolicy _current;
        private bool _issued;

        internal BloodFXPolicy Current => _current;

        internal bool HasIssued => _issued;

        /// <summary>New session: nothing issued, epoch restarts, history forgotten.</summary>
        internal void Reset()
        {
            _current = BloodFXPolicy.NotAllowed;
            _issued = false;
            Array.Clear(_history, 0, _history.Length);
            _historyCount = 0;
            _historyNext = 0;
        }

        /// <summary>
        /// Adopts <paramref name="decided"/> under the next epoch when its content differs. True
        /// when a new epoch was issued (the caller publishes it).
        /// </summary>
        internal bool Apply(in BloodFXPolicy decided)
        {
            if (_issued && _current.SameContentAs(decided))
                return false;

            uint next = unchecked(_current.Epoch + 1u);
            if (next == 0u)
                next = 1u;

            _current = decided.WithEpoch(next);
            _issued = true;

            _history[_historyNext] = _current;
            _historyNext = (_historyNext + 1) % IssuedHistory;
            if (_historyCount < IssuedHistory)
                _historyCount++;

            return true;
        }

        /// <summary>The policy issued under <paramref name="epoch"/>, when it is one of the last <see cref="IssuedHistory"/>.</summary>
        internal bool TryGetIssued(uint epoch, out BloodFXPolicy policy)
        {
            for (int i = 0; i < _historyCount; i++)
            {
                if (_history[i].Epoch == epoch)
                {
                    policy = _history[i];
                    return true;
                }
            }

            policy = default;
            return false;
        }
    }

    /// <summary>
    /// A client's view of the host policy (#1301). Plain BCL.
    ///
    /// <para>Default, and after every session reset, is <see cref="BloodFXPolicy.NotAllowed"/>. A
    /// policy older than the one held (lower epoch) is ignored; the same epoch re-applies, which is
    /// what a targeted reply to a retried Hello looks like, unless it is a lower
    /// <see cref="BloodFXPolicy.Version"/> than the one held: a host on this build sends each
    /// epoch as Policy.v8, Policy.v7, Policy.v6, Policy.v5, Policy.v4, Policy.v3 and then Policy.v2
    /// (#1571, #1702), and the older copies, there for older BloodVFX peers, must not drop the
    /// throw-impact row, Earth Leviathan row, head crush row, source allowances, impact tear or
    /// velocity rules a newer copy brought.</para>
    /// </summary>
    internal sealed class BloodFXClientPolicy
    {
        private BloodFXPolicy _current;
        private bool _received;

        internal BloodFXPolicy Current => _current;

        internal bool Received => _received;

        internal bool TryApply(in BloodFXPolicy incoming)
        {
            if (_received
                && (incoming.Epoch < _current.Epoch || (incoming.Epoch == _current.Epoch && incoming.Version < _current.Version)))
            {
                return false;
            }

            _current = incoming;
            _received = true;
            return true;
        }

        internal void Reset()
        {
            _current = BloodFXPolicy.NotAllowed;
            _received = false;
        }
    }
}
