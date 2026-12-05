using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The vanilla <c>KillPlayer</c> arguments a kind handler may change on the victim's machine,
    /// passed by ref to <see cref="IBloodFXGibKindHandler.ApplyOwner"/>.
    /// </summary>
    internal struct BloodFXGibKillArgs
    {
        public bool SpawnBody;
        public int DeathAnimation;
        public bool SetOverrideDropItems;

        /// <summary>
        /// Read-only input (#1414 S2): the roll seed the death was decided with. The host
        /// recomputes the same seed from the claim, so both ends draw the same limbs from it.
        /// </summary>
        public uint RollSeed;

        /// <summary>Read-only input: the host policy's 'Limbs That Can Come Off' the death was decided under.</summary>
        public BloodFXGibLimbs PartialLimbs;

        /// <summary>
        /// Read-only input (#1571): the body-frame velocity a Partial aims its limb with
        /// (<see cref="BloodFXGibResolver.PartialLimbAim"/>); zero keeps the plain limb roll.
        /// The host derives the same value from the claim.
        /// </summary>
        public BloodFXGibVec3 LimbAim;

        /// <summary>
        /// Read-only input: the death is a head crush (<see cref="BloodFXGibResolver.PartialLimbs"/>),
        /// shown on the head-gone ragdoll with no roll.
        /// </summary>
        public bool Crush;
    }

    /// <summary>
    /// What one gib kind does at each step of a gib death (#1414): on the victim's machine before
    /// vanilla runs, on the host once the claim is certified, and on every other peer when the
    /// outcome arrives.
    /// </summary>
    internal interface IBloodFXGibKindHandler
    {
        BloodFXGibKind Kind { get; }

        /// <summary>The death must originally have had spawnBody true (the kind removes or uses the body).</summary>
        bool RequiresBody { get; }

        /// <summary>Victim's KillPlayer prefix, after this kind was selected: edits the vanilla arguments.</summary>
        void ApplyOwner(ref BloodFXGibKillArgs args);

        /// <summary>Host, after the ledger accepted the claim. The host shows its own outcome here.</summary>
        void OnHostCertified(int slot, in BloodFXGibOutcome outcome);

        /// <summary>A client received the host's outcome (world space).</summary>
        void ShowOutcome(in BloodFXGibOutcome outcome);
    }

    /// <summary>
    /// The handler of each gib kind this build can show (#1414). A kind without a handler is itself
    /// never selected: a source rule naming it falls through to the cause rules, and a cause-path
    /// kind without a handler stays vanilla. Plain BCL; main thread only.
    /// </summary>
    internal static class BloodFXGibKindRegistry
    {
        private static readonly IBloodFXGibKindHandler[] Handlers =
            new IBloodFXGibKindHandler[BloodFXGibKinds.MaxKindValue + 1];

        private static byte _registeredMask;

        /// <summary>One <see cref="BloodFXGibKinds.Bit"/> per registered kind; bit 0 (None) is never set.</summary>
        internal static byte RegisteredMask => _registeredMask;

        /// <summary>Registers <paramref name="handler"/> for its kind, replacing any handler of that kind.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
        /// <exception cref="ArgumentException">The handler's kind is None or undefined.</exception>
        internal static void Register(IBloodFXGibKindHandler handler)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            BloodFXGibKind kind = handler.Kind;
            if (!BloodFXGibKinds.IsDefined((int)kind))
                throw new ArgumentException($"A gib kind handler needs a defined kind, not {kind}.", nameof(handler));

            Handlers[(int)kind] = handler;
            _registeredMask |= BloodFXGibKinds.Bit(kind);
        }

        /// <summary>Removes the handler of <paramref name="kind"/>. True when one was registered.</summary>
        internal static bool Unregister(BloodFXGibKind kind)
        {
            if (!BloodFXGibKinds.IsDefined((int)kind) || Handlers[(int)kind] == null)
                return false;

            Handlers[(int)kind] = null;
            _registeredMask &= (byte)~BloodFXGibKinds.Bit(kind);
            return true;
        }

        internal static bool TryGet(BloodFXGibKind kind, out IBloodFXGibKindHandler handler)
        {
            handler = BloodFXGibKinds.IsDefined((int)kind) ? Handlers[(int)kind] : null;
            return handler != null;
        }
    }
}
