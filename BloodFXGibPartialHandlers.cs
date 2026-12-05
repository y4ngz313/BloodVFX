using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Where the host's Partial, Split and Tear handlers hand a certified death (#1414 S2): the
    /// Unity side records it for joiners, sends it on GibPartial.v1 and shows it here. Each
    /// <see cref="IBloodFXGibKindHandler.OnHostCertified"/> call makes exactly one call here.
    /// </summary>
    internal interface IBloodFXGibPartialSink
    {
        /// <summary>The host certified <paramref name="message"/> for <paramref name="slot"/>.</summary>
        void Publish(int slot, in BloodFXGibPartialMessage message);

        /// <summary>The certified death has nothing to show; <paramref name="reason"/> says why (Debug).</summary>
        void Skip(int slot, BloodFXGibKind kind, string reason);
    }

    /// <summary>
    /// The Partial, Split and Tear gib kinds (#1414 S2, D-c..D-e): the body stays, and the kind
    /// takes limbs off it or cuts it. One instance per kind, registered in
    /// <see cref="BloodFXGibKindRegistry"/> when the partial network installs. Plain BCL.
    ///
    /// <para><b>Owner.</b> The victim's KillPlayer prefix keeps the body and only picks the
    /// ragdoll (<see cref="BloodFXGibPartialVariants.ChooseDeathAnimation"/>): Split the sliced
    /// one, a Partial that takes the head a head variant in place of the plain one, a head crush
    /// the head-gone one. Vanilla carries <c>deathAnimation</c> to every peer, so no other machine
    /// needs telling.</para>
    ///
    /// <para><b>Host.</b> Once the claim is certified the handler plans the limbs and hands one
    /// <see cref="BloodFXGibPartialMessage"/> to <see cref="Sink"/>: Partial the one limb the
    /// victim's own roll seed draws (the claim stash holds it), Tear the dog's plan from the
    /// outcome seed, Split none. These kinds never touch the head body
    /// (<c>BloodFXHeadBodyHost</c>); a torn head is cosmetic (D-i).</para>
    /// </summary>
    internal sealed class BloodFXGibPartialHandler : IBloodFXGibKindHandler
    {
        /// <summary>
        /// The ragdoll indices this machine resolved from <c>StartOfRound.playerRagdolls</c>. Null,
        /// or a function returning <see cref="BloodFXGibRagdollIndices.Unresolved"/>, keeps every
        /// death on its own ragdoll.
        /// </summary>
        internal static Func<BloodFXGibRagdollIndices> Indices;

        /// <summary>Receives each certified death on the host; null drops them.</summary>
        internal static IBloodFXGibPartialSink Sink;

        /// <summary><see cref="Indices"/> now, or <see cref="BloodFXGibRagdollIndices.Unresolved"/> without it.</summary>
        internal static BloodFXGibRagdollIndices CurrentIndices => Indices != null ? Indices() : BloodFXGibRagdollIndices.Unresolved;

        /// <summary>
        /// This machine can show a head crush: its head-gone ragdoll resolved at an index a crush
        /// swaps to (<see cref="BloodFXGibPartialVariants.TryCrushDeathAnimation"/>); false until
        /// the ragdolls are resolved.
        /// </summary>
        internal static bool HeadGoneReady => BloodFXGibPartialVariants.TryCrushDeathAnimation(-1, CurrentIndices, out _);

        /// <exception cref="ArgumentException"><paramref name="kind"/> is not Partial, Split or Tear.</exception>
        internal BloodFXGibPartialHandler(BloodFXGibKind kind)
        {
            if (kind != BloodFXGibKind.Partial && kind != BloodFXGibKind.Split && kind != BloodFXGibKind.Tear)
                throw new ArgumentException($"A partial gib handler is for Partial, Split or Tear, not {kind}.", nameof(kind));

            Kind = kind;
        }

        public BloodFXGibKind Kind { get; }

        public bool RequiresBody => true;

        /// <summary>
        /// Keeps the body and the drop override as vanilla had them; only the ragdoll may change.
        /// The Partial limb is drawn here from the same roll seed, limb rules and limb aim the host
        /// uses; a head crush takes the head-gone ragdoll with no roll.
        /// </summary>
        public void ApplyOwner(ref BloodFXGibKillArgs args)
        {
            if (args.Crush)
            {
                BloodFXGibPartialVariants.TryCrushDeathAnimation(args.DeathAnimation, CurrentIndices, out args.DeathAnimation);
                return;
            }

            BloodFXGibPartialLimb limb = Kind == BloodFXGibKind.Partial
                ? BloodFXGibPartialPlan.AimedLimb(args.RollSeed, args.PartialLimbs, args.LimbAim)
                : BloodFXGibPartialLimb.None;
            args.DeathAnimation = BloodFXGibPartialVariants.ChooseDeathAnimation(Kind, limb, args.DeathAnimation, CurrentIndices, args.RollSeed);
        }

        public void OnHostCertified(int slot, in BloodFXGibOutcome outcome)
        {
            // The stash entry is taken for every kind, so none lingers past its death; only
            // Partial needs its values.
            bool stashed = BloodFXGibPartialClaimStash.TryTake(
                slot, Kind, out uint rollSeed, out BloodFXGibLimbs allowed, out BloodFXGibVec3 limbAim, out bool crush);
            BloodFXGibPartialLimb limbs;
            switch (Kind)
            {
                case BloodFXGibKind.Partial:
                    if (!stashed)
                    {
                        Sink?.Skip(slot, Kind, "the host kept no roll for this claim");
                        return;
                    }

                    limbs = BloodFXGibPartialPlan.AimedLimb(rollSeed, allowed, limbAim);
                    if (limbs == BloodFXGibPartialLimb.None)
                    {
                        Sink?.Skip(slot, Kind, "'" + BloodFXGibRuleConfig.PartialLimbsKey + "' allowed no limb when the death was rolled");
                        return;
                    }

                    break;

                case BloodFXGibKind.Tear:
                    limbs = BloodFXGibPartialPlan.DogTears(outcome.Seed).Mask;
                    break;

                default:
                    limbs = BloodFXGibPartialLimb.None;
                    break;
            }

            var message = new BloodFXGibPartialMessage(
                outcome.DeathId, slot, Kind, limbs, false, outcome.Seed, outcome.Velocity, outcome.SuitId, outcome.LifetimeSeconds, crush);
            Sink?.Publish(slot, message);
        }

        public void ShowOutcome(in BloodFXGibOutcome outcome)
        {
            // Nothing: these kinds travel on GibPartial.v1, never on GibOutcome, so a client
            // shows them from that message (BloodFXGibPartialNetwork) and this is never reached.
        }
    }
}
