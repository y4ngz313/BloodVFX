namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What a peer does to a ragdoll for one GibPartial message or dog tear (#1414 D-e, D-h).</summary>
    internal readonly struct BloodFXGibPartialActions
    {
        /// <summary>Nothing to do.</summary>
        internal static readonly BloodFXGibPartialActions None = default;

        /// <summary>Limbs whose bone chain is hidden and switched off on the ragdoll.</summary>
        internal readonly BloodFXGibPartialLimb HideLimbs;

        /// <summary>Limbs that each spawn one gib piece (<see cref="BloodFXGibPartialLimbs.PieceCategory"/>).</summary>
        internal readonly BloodFXGibPartialLimb PieceLimbs;

        /// <summary>Chunks thrown along the message velocity (Split only).</summary>
        internal readonly int ChunkCount;

        /// <summary>A blood burst at the wound.</summary>
        internal readonly bool Blood;

        /// <summary>The burst sits at the waist rather than a limb root (Split).</summary>
        internal readonly bool BloodAtWaist;

        /// <summary>The blood is the head crush's blast (<c>BloodFXDirector.PlayHeadBurst</c>) rather than a limb spurt.</summary>
        internal readonly bool HeadBurst;

        internal BloodFXGibPartialActions(
            BloodFXGibPartialLimb hideLimbs, BloodFXGibPartialLimb pieceLimbs, int chunkCount, bool blood, bool bloodAtWaist, bool headBurst = false)
        {
            HideLimbs = hideLimbs;
            PieceLimbs = pieceLimbs;
            ChunkCount = chunkCount;
            Blood = blood;
            BloodAtWaist = bloodAtWaist;
            HeadBurst = headBurst;
        }

        internal bool IsNone => HideLimbs == BloodFXGibPartialLimb.None && PieceLimbs == BloodFXGibPartialLimb.None && ChunkCount == 0 && !Blood;
    }

    /// <summary>
    /// The pure decision of what a peer shows (#1414 D-e, D-h). Plain BCL. <c>variant</c> is the
    /// peer's own ragdoll for the slot (<see cref="BloodFXGibPartialVariants.Classify"/>): a head
    /// variant already lacks the head, so its head is never hidden again.
    /// </summary>
    internal static class BloodFXGibPartialApply
    {
        /// <summary>
        /// A GibPartial message. Replay: hide only (Split replays nothing). Partial: the limb's
        /// tear; the head on a head-gone ragdoll spawns the head piece with blood and hides
        /// nothing, on a head-burst ragdoll (vanilla's head flies) only blood; a crush
        /// <see cref="DecideCrush"/>. Split: blood at the waist and
        /// <see cref="BloodFXGibPartialPlan.SplitChunkCount"/> chunks. A live Tear decides nothing
        /// here: its tears come from <see cref="BloodFXGibPartialDogTimeline"/> through
        /// <see cref="DecideTear"/>.
        /// </summary>
        internal static BloodFXGibPartialActions Decide(in BloodFXGibPartialMessage msg, BloodFXGibRagdollVariant variant)
        {
            if (msg.Replay)
            {
                if (msg.Kind == BloodFXGibKind.Split)
                    return BloodFXGibPartialActions.None;

                return new BloodFXGibPartialActions(WithoutMissingHead(msg.Limbs, variant), BloodFXGibPartialLimb.None, 0, false, false);
            }

            switch (msg.Kind)
            {
                case BloodFXGibKind.Partial:
                    return msg.Crush ? DecideCrush(variant) : Tear(msg.Limbs, variant);
                case BloodFXGibKind.Split:
                    return new BloodFXGibPartialActions(
                        BloodFXGibPartialLimb.None, BloodFXGibPartialLimb.None, BloodFXGibPartialPlan.SplitChunkCount(msg.Seed), true, true);
                default:
                    return BloodFXGibPartialActions.None;
            }
        }

        /// <summary>One dog tear: Silent hides only, otherwise the same as a Partial of that limb.</summary>
        internal static BloodFXGibPartialActions DecideTear(BloodFXGibDogTearEvent e, BloodFXGibRagdollVariant variant)
        {
            if (e.Silent)
                return new BloodFXGibPartialActions(WithoutMissingHead(e.Limb, variant), BloodFXGibPartialLimb.None, 0, false, false);

            return Tear(e.Limb, variant);
        }

        /// <summary>
        /// One impact tear (#1571 Track B): the same as a Partial of that limb, except that a head
        /// variant's missing head has nothing to tear, so it does nothing (no piece, no blood).
        /// </summary>
        internal static BloodFXGibPartialActions DecideImpactTear(BloodFXGibPartialLimb limb, BloodFXGibRagdollVariant variant)
        {
            BloodFXGibPartialLimb present = WithoutMissingHead(limb, variant);
            if (present == BloodFXGibPartialLimb.None)
                return BloodFXGibPartialActions.None;

            return Tear(present, variant);
        }

        /// <summary>
        /// A live head crush: the head burst's blast leaves the neck and no head piece spawns. A
        /// head variant already lacks the head and hides nothing; any other ragdoll hides its head chain.
        /// </summary>
        internal static BloodFXGibPartialActions DecideCrush(BloodFXGibRagdollVariant variant)
        {
            BloodFXGibPartialActions tear = Tear(BloodFXGibPartialLimb.Head, variant);
            return new BloodFXGibPartialActions(tear.HideLimbs, BloodFXGibPartialLimb.None, 0, true, false, headBurst: true);
        }

        private static BloodFXGibPartialActions Tear(BloodFXGibPartialLimb limbs, BloodFXGibRagdollVariant variant)
        {
            if ((limbs & BloodFXGibPartialLimb.Head) != 0)
            {
                BloodFXGibPartialLimb others = limbs & ~BloodFXGibPartialLimb.Head;
                if (variant == BloodFXGibRagdollVariant.HeadGone)
                    return new BloodFXGibPartialActions(others, limbs, 0, true, false);
                if (variant == BloodFXGibRagdollVariant.HeadBurst)
                    return new BloodFXGibPartialActions(others, others, 0, true, false);
            }

            return new BloodFXGibPartialActions(limbs, limbs, 0, true, false);
        }

        private static BloodFXGibPartialLimb WithoutMissingHead(BloodFXGibPartialLimb limbs, BloodFXGibRagdollVariant variant)
        {
            return variant == BloodFXGibRagdollVariant.HeadGone || variant == BloodFXGibRagdollVariant.HeadBurst
                ? limbs & ~BloodFXGibPartialLimb.Head
                : limbs;
        }
    }
}
