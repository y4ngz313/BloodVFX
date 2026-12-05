namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Why a death got the kind it got.</summary>
    internal enum BloodFXGibResolveReason
    {
        /// <summary>A rule selected <see cref="BloodFXGibResolution.Kind"/>.</summary>
        Selected,

        /// <summary>The policy does not grant gibs, or carries no rules (an older host).</summary>
        NoPolicy,

        /// <summary>The death's source rule is Off: vanilla, whatever the cause.</summary>
        SourceOff,

        /// <summary>A cause-path rule's kind (Partial) has no handler on the host or on this machine.</summary>
        NoHandler,

        /// <summary>The rule's chance roll missed.</summary>
        ChanceMissed,

        /// <summary>No source rule, no velocity rule and no cause rule selects the death (or the cause is refused).</summary>
        CauseNotSelected,

        /// <summary>The kind needs the body, but the death was going to leave none.</summary>
        NeedsBody
    }

    /// <summary>The outcome of resolving one death against the gib rules.</summary>
    internal readonly struct BloodFXGibResolution
    {
        /// <summary>The selected kind; None means the death stays vanilla.</summary>
        internal readonly BloodFXGibKind Kind;

        /// <summary>The kind the deciding rule names, even when it was not selected; None when no rule applied.</summary>
        internal readonly BloodFXGibKind RuleKind;

        /// <summary>The source rule that decided (<see cref="BloodFXGibSourceTable"/> index), -1 on the velocity and cause paths and for a source allowance.</summary>
        internal readonly int SourceIndex;

        /// <summary>The death's source key in canonical spelling, or "" without a source; kept when another path decided.</summary>
        internal readonly string SourceKey;

        internal readonly BloodFXGibResolveReason Reason;

        /// <summary>
        /// The kind the death's source rule names but neither the host nor this machine can show,
        /// so the velocity and cause paths decided instead; None otherwise.
        /// </summary>
        internal readonly BloodFXGibKind MissingKind;

        internal BloodFXGibResolution(
            BloodFXGibKind kind,
            BloodFXGibKind ruleKind,
            int sourceIndex,
            string sourceKey,
            BloodFXGibResolveReason reason,
            BloodFXGibKind missingKind)
        {
            Kind = kind;
            RuleKind = ruleKind;
            SourceIndex = sourceIndex;
            SourceKey = sourceKey ?? string.Empty;
            Reason = reason;
            MissingKind = missingKind;
        }
    }

    /// <summary>
    /// Which gib kind a death gets (#1414, #1571, #1702). Plain BCL: the victim resolves its own
    /// death with it, and the host recomputes the same answer from the claim under the policy of
    /// the claim's epoch, so a claim for any other kind is refused.
    ///
    /// <para>Order: no policy or no rules → vanilla. A death with a source follows that source's
    /// rule (the cause is not consulted, so a Jester's Mauling or a Ghost Girl's Unknown may
    /// gib): Off → vanilla; a kind with a handler on both sides → the chance roll decides; a kind
    /// without one (Tear or Spill on a build without their outcomes) → the paths below decide, as
    /// for a death without a source, and <see cref="BloodFXGibResolution.MissingKind"/> names it.
    /// Then the velocity rules (#1571), for a death that keeps its body under rules that carry
    /// them (<see cref="BloodFXGibMotion"/>): a body at least 'Burst Speed' fast bursts
    /// (Full) when its cause is vetted as safe without a body; otherwise one at least 'Limb
    /// Loss Speed' fast takes one limb (Partial), or splits (Split) when it drew the sliced
    /// ragdoll. A threshold of 0 is off, a kind without a handler on both sides falls through,
    /// and no chance is rolled. The cause path runs last and only for causes this build vets as
    /// safe without a body: a cause in 'Deaths That Burst The Body' bursts (Full) when its chance
    /// passes; otherwise a cause in 'Limb Loss Deaths' takes the partial roll.</para>
    ///
    /// <para><b>Source allowances (#1702).</b> A death whose source has a Policy.v5 allowance,
    /// decided by a peer that reads them (<see cref="BloodFXFeatures.GibSourceAllowances"/>),
    /// follows the allowance instead of everything above: the requested kind (the claim's kind on
    /// the host) when the allowance holds it, both sides have its handler, and the Source-channel
    /// roll passes the allowance's chance; vanilla otherwise, never another path, so the owner and
    /// the host can only disagree on a forged kind. Any other death resolves exactly as above.
    /// The head crush key always has an allowance (Off unless the policy honours its Policy.v6
    /// row), so it never reaches the paths above, and its Partial takes the head alone
    /// (<see cref="PartialLimbs"/>).</para>
    /// </summary>
    internal static class BloodFXGibResolver
    {
        /// <summary>Rule selection only; identical on the victim and the host.</summary>
        /// <param name="motion">What the velocity rules judge the death on; <see cref="BloodFXGibMotion.None"/> skips them.</param>
        /// <param name="localKindMask">The kinds the victim has handlers for: <see cref="BloodFXGibKindRegistry.RegisteredMask"/> on the victim, the kinds it announced on the host (#1414 S2).</param>
        internal static BloodFXGibResolution Resolve(
            in BloodFXPolicy policy,
            string sourceKey,
            int cause,
            in BloodFXGibMotion motion,
            uint rollSeed,
            uint supportedCauseMask,
            byte localKindMask)
        {
            bool hasSource = !string.IsNullOrEmpty(sourceKey);
            int sourceIndex = hasSource ? BloodFXGibSourceTable.RuleIndexFor(sourceKey) : -1;
            string canonicalKey = hasSource ? BloodFXGibSourceTable.Canonical(sourceKey) : string.Empty;

            if (!policy.GibAllowed || !policy.HasRules)
                return Vanilla(BloodFXGibKind.None, sourceIndex, canonicalKey, BloodFXGibResolveReason.NoPolicy, BloodFXGibKind.None);

            BloodFXGibRules rules = policy.Rules;
            int available = rules.HostKindMask & localKindMask;
            BloodFXGibKind missing = BloodFXGibKind.None;

            if (hasSource)
            {
                BloodFXGibSourceRule rule = rules.Source(sourceIndex);
                if (rule.Kind == BloodFXGibKind.None || !BloodFXGibSourceTable.Allows(sourceIndex, rule.Kind))
                    return Vanilla(rule.Kind, sourceIndex, canonicalKey, BloodFXGibResolveReason.SourceOff, BloodFXGibKind.None);

                if ((available & BloodFXGibKinds.Bit(rule.Kind)) != 0)
                {
                    if (!BloodFXGibRoll.Passes(rollSeed, BloodFXGibRollChannel.Source, rule.Chance))
                        return Vanilla(rule.Kind, sourceIndex, canonicalKey, BloodFXGibResolveReason.ChanceMissed, BloodFXGibKind.None);

                    return new BloodFXGibResolution(
                        rule.Kind, rule.Kind, sourceIndex, canonicalKey, BloodFXGibResolveReason.Selected, BloodFXGibKind.None);
                }

                // No handler for the source's kind: the death follows the velocity and cause
                // rules, as an untagged one would, and keeps its source key so the claim carries it.
                missing = rule.Kind;
            }

            BloodFXGibKind byVelocity = VelocityKind(rules, motion, cause, supportedCauseMask, available);
            if (byVelocity != BloodFXGibKind.None)
                return new BloodFXGibResolution(byVelocity, byVelocity, -1, canonicalKey, BloodFXGibResolveReason.Selected, missing);

            // Cause path: refused causes (their killers need the body) stay refused.
            if (!BloodFXCauseMask.Contains(supportedCauseMask, cause))
                return Vanilla(BloodFXGibKind.None, -1, canonicalKey, BloodFXGibResolveReason.CauseNotSelected, missing);

            bool deathCause = BloodFXCauseMask.Contains(policy.CauseMask, cause);
            if (deathCause
                && (available & BloodFXGibKinds.Bit(BloodFXGibKind.Full)) != 0
                && BloodFXGibRoll.Passes(rollSeed, BloodFXGibRollChannel.Death, rules.DeathChance))
            {
                return new BloodFXGibResolution(
                    BloodFXGibKind.Full, BloodFXGibKind.Full, -1, canonicalKey, BloodFXGibResolveReason.Selected, missing);
            }

            if (BloodFXCauseMask.Contains(rules.PartialCauseMask, cause))
            {
                if ((available & BloodFXGibKinds.Bit(BloodFXGibKind.Partial)) == 0)
                    return Vanilla(BloodFXGibKind.Partial, -1, canonicalKey, BloodFXGibResolveReason.NoHandler, missing);
                if (!BloodFXGibRoll.Passes(rollSeed, BloodFXGibRollChannel.Partial, rules.PartialChance))
                    return Vanilla(BloodFXGibKind.Partial, -1, canonicalKey, BloodFXGibResolveReason.ChanceMissed, missing);

                return new BloodFXGibResolution(
                    BloodFXGibKind.Partial, BloodFXGibKind.Partial, -1, canonicalKey, BloodFXGibResolveReason.Selected, missing);
            }

            return deathCause
                ? Vanilla(BloodFXGibKind.Full, -1, canonicalKey, BloodFXGibResolveReason.ChanceMissed, missing)
                : Vanilla(BloodFXGibKind.None, -1, canonicalKey, BloodFXGibResolveReason.CauseNotSelected, missing);
        }

        /// <summary>
        /// The victim's decision: the source's Policy.v5 allowance when the policy carries one
        /// (this build always announces <see cref="BloodFXFeatures.GibSourceAllowances"/>, so the
        /// host judges its claim the same way), otherwise <see cref="Resolve"/>, both against this
        /// machine's handlers; then vanilla when the selected kind needs a body the death was never
        /// going to leave.
        /// </summary>
        /// <param name="requestedKind">The kind the death's tag asked for (<c>BloodFXGibPendingSource.RequestedKind</c>); None for a vanilla killer, and for a death an Off source allowance holds vanilla (<c>BloodFXGibApiGate.HoldsVanilla</c>), which <see cref="ResolveAllowance"/> keeps vanilla.</param>
        internal static BloodFXGibResolution ResolveOwner(
            in BloodFXPolicy policy,
            string sourceKey,
            BloodFXGibKind requestedKind,
            int cause,
            bool originalSpawnBody,
            in BloodFXGibMotion motion,
            uint rollSeed,
            uint supportedCauseMask)
        {
            BloodFXGibResolution resolution = policy.TryGetAllowance(sourceKey, out BloodFXGibSourceAllowance allowance)
                ? ResolveAllowance(policy, allowance, requestedKind, rollSeed, BloodFXGibKindRegistry.RegisteredMask)
                : Resolve(policy, sourceKey, cause, motion, rollSeed, supportedCauseMask, BloodFXGibKindRegistry.RegisteredMask);
            if (resolution.Reason != BloodFXGibResolveReason.Selected || originalSpawnBody)
                return resolution;

            if (BloodFXGibKindRegistry.TryGet(resolution.Kind, out IBloodFXGibKindHandler handler) && handler.RequiresBody)
            {
                return Vanilla(
                    resolution.Kind,
                    resolution.SourceIndex,
                    resolution.SourceKey,
                    BloodFXGibResolveReason.NeedsBody,
                    resolution.MissingKind);
            }

            return resolution;
        }

        /// <summary>
        /// Host: the kind <paramref name="claim"/> must carry under <paramref name="policyAtEpoch"/>,
        /// the policy the host issued under the claim's epoch. Recomputes the victim's roll, whose
        /// seed comes back in <paramref name="rollSeed"/>, and judges the velocity rules on the
        /// claim's own quantised velocity (<see cref="BloodFXGibClaim.Motion"/>; none for a
        /// GibClaim.v2). The kinds available are the host's
        /// (<see cref="BloodFXGibRules.HostKindMask"/>) and the victim's (#1414 S2): the victim
        /// rolled with its own handlers, so the host uses the kinds the victim announced. A claim
        /// whose source has a Policy.v5 allowance follows it (the claim's kind is the one asked for)
        /// only when its sender announced <see cref="BloodFXFeatures.GibSourceAllowances"/>
        /// (#1702); an older sender decided by the legacy rule, so the host does too. A key with a
        /// fixed limb (the head crush) always follows its allowance, and only from a sender that
        /// announced <see cref="BloodFXFeatures.GibHeadCrush"/>; from any other sender it expects None.
        /// A claim under <see cref="BloodFXGibSourceAllowances.ThrowImpactKey"/> follows its
        /// Policy.v8 allowance only from a sender that announced
        /// <see cref="BloodFXFeatures.GibThrowImpact"/>; an older sender read no row for it and
        /// decided it by 'Modded Creature', so the host does too.
        /// A claim under the Earth Leviathan key from a sender that did not announce
        /// <see cref="BloodFXFeatures.GibEarthLeviathan"/> follows the 'Modded Creature' rule: that
        /// sender's table has no such source, so it decided the key by that rule.
        /// </summary>
        /// <param name="victimKindMask">The kinds the claim's sender can show (<c>BloodFXNet.VictimKindMask</c>).</param>
        /// <param name="victimFeatures">The feature bits the claim's sender announced (<c>BloodFXNet.VictimFeatures</c>).</param>
        internal static BloodFXGibKind ExpectedKind(
            in BloodFXPolicy policyAtEpoch,
            in BloodFXGibClaim claim,
            uint supportedCauseMask,
            byte victimKindMask,
            BloodFXFeatures victimFeatures,
            out uint rollSeed)
        {
            rollSeed = BloodFXGibRoll.Seed(policyAtEpoch.Epoch, claim.Slot, claim.DeathCounter, policyAtEpoch.Rules.RoundSalt);
            bool fixedLimb = BloodFXGibSourceAllowances.FixedLimb(claim.SourceKey) != BloodFXGibLimbs.None;
            if (fixedLimb && (victimFeatures & BloodFXFeatures.GibHeadCrush) == 0)
                return BloodFXGibKind.None;

            bool throwImpact = BloodFXGibSourceAllowances.IsThrowImpactKey(claim.SourceKey);
            bool allowanceCapable = fixedLimb
                || (throwImpact
                    ? (victimFeatures & BloodFXFeatures.GibThrowImpact) != 0
                    : (victimFeatures & BloodFXFeatures.GibSourceAllowances) != 0);
            if (allowanceCapable && policyAtEpoch.TryGetAllowance(claim.SourceKey, out BloodFXGibSourceAllowance allowance))
            {
                return ResolveAllowance(policyAtEpoch, allowance, claim.Kind, rollSeed, victimKindMask).Kind;
            }

            string ruleKey = (victimFeatures & BloodFXFeatures.GibEarthLeviathan) == 0
                && BloodFXGibSourceTable.TryFind(claim.SourceKey, out int sourceIndex)
                && sourceIndex == BloodFXGibSourceTable.EarthLeviathanIndex
                    ? BloodFXGibSourceTable.Key(BloodFXGibSourceTable.CreatureModIndex)
                    : claim.SourceKey;
            return Resolve(policyAtEpoch, ruleKey, claim.Cause, claim.Motion, rollSeed, supportedCauseMask, victimKindMask).Kind;
        }

        /// <summary>
        /// The limbs a death of <paramref name="kind"/> under <paramref name="sourceKey"/> may take,
        /// the same on the victim and the host: a Partial whose key fixes a limb
        /// (<see cref="BloodFXGibSourceAllowances.FixedLimb"/>) takes that limb alone and is a crush
        /// (<paramref name="crush"/>), so no seed or aim can draw another; every other death takes
        /// the policy's 'Limbs That Can Come Off'.
        /// </summary>
        internal static BloodFXGibLimbs PartialLimbs(BloodFXGibKind kind, string sourceKey, in BloodFXPolicy policy, out bool crush)
        {
            BloodFXGibLimbs fixedLimb = kind == BloodFXGibKind.Partial ? BloodFXGibSourceAllowances.FixedLimb(sourceKey) : BloodFXGibLimbs.None;
            crush = fixedLimb != BloodFXGibLimbs.None;
            return crush ? fixedLimb : policy.Rules.PartialLimbs;
        }

        /// <summary>
        /// The body-frame velocity a Partial death aims its limb with
        /// (<see cref="BloodFXGibPartialPlan.AimedLimb"/>): the motion's when it reaches 'Gib
        /// Partial Velocity' (the velocity rules chose the Partial), otherwise zero, which keeps
        /// the plain limb roll. The victim and the host call it with the same rules and motion.
        /// </summary>
        internal static BloodFXGibVec3 PartialLimbAim(in BloodFXGibRules rules, in BloodFXGibMotion motion)
        {
            return MeetsThreshold(rules, motion, rules.PartialVelocity) ? motion.BodyFrameVelocity : default;
        }

        // The velocity rules' kind for the death, or None when they leave it to the cause path.
        private static BloodFXGibKind VelocityKind(
            in BloodFXGibRules rules, in BloodFXGibMotion motion, int cause, uint supportedCauseMask, int available)
        {
            // Full removes the body, so it is only for a cause vetted as safe without one.
            if (MeetsThreshold(rules, motion, rules.FullVelocity)
                && BloodFXCauseMask.Contains(supportedCauseMask, cause)
                && (available & BloodFXGibKinds.Bit(BloodFXGibKind.Full)) != 0)
            {
                return BloodFXGibKind.Full;
            }

            if (MeetsThreshold(rules, motion, rules.PartialVelocity))
            {
                BloodFXGibKind kind = motion.Sliced ? BloodFXGibKind.Split : BloodFXGibKind.Partial;
                if ((available & BloodFXGibKinds.Bit(kind)) != 0)
                    return kind;
            }

            return BloodFXGibKind.None;
        }

        // A threshold of 0 is off; the motion must apply and the rules must carry the velocity rules.
        private static bool MeetsThreshold(in BloodFXGibRules rules, in BloodFXGibMotion motion, float threshold)
        {
            return motion.Applies && rules.HasVelocityRules && threshold > 0f && motion.Speed >= threshold;
        }

        // A death under its source's Policy.v5 allowance (#1702): the requested kind or vanilla.
        private static BloodFXGibResolution ResolveAllowance(
            in BloodFXPolicy policy, in BloodFXGibSourceAllowance allowance, BloodFXGibKind requestedKind, uint rollSeed, byte localKindMask)
        {
            if (!policy.GibAllowed || !policy.HasRules)
                return Vanilla(BloodFXGibKind.None, -1, allowance.SourceKey, BloodFXGibResolveReason.NoPolicy, BloodFXGibKind.None);

            if (!allowance.Allows(requestedKind))
                return Vanilla(requestedKind, -1, allowance.SourceKey, BloodFXGibResolveReason.SourceOff, BloodFXGibKind.None);

            if ((policy.Rules.HostKindMask & localKindMask & BloodFXGibKinds.Bit(requestedKind)) == 0)
                return Vanilla(requestedKind, -1, allowance.SourceKey, BloodFXGibResolveReason.NoHandler, BloodFXGibKind.None);

            if (!BloodFXGibRoll.Passes(rollSeed, BloodFXGibRollChannel.Source, allowance.Chance))
                return Vanilla(requestedKind, -1, allowance.SourceKey, BloodFXGibResolveReason.ChanceMissed, BloodFXGibKind.None);

            return new BloodFXGibResolution(
                requestedKind, requestedKind, -1, allowance.SourceKey, BloodFXGibResolveReason.Selected, BloodFXGibKind.None);
        }

        private static BloodFXGibResolution Vanilla(
            BloodFXGibKind ruleKind, int sourceIndex, string sourceKey, BloodFXGibResolveReason reason, BloodFXGibKind missingKind)
        {
            return new BloodFXGibResolution(BloodFXGibKind.None, ruleKind, sourceIndex, sourceKey, reason, missingKind);
        }
    }
}
