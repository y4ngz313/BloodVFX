using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Whether a gib claim's sender may speak for a player slot, as pure arithmetic on plain values.
    /// <see cref="BloodFXNet.SenderOwnsSlot"/> gathers the Unity values and calls
    /// <see cref="SenderOwnsSlot"/>. Plain BCL so the regression suite can execute it.
    /// </summary>
    internal static class BloodFXSlotClaim
    {
        /// <summary>
        /// True when <paramref name="senderClientId"/> controls player slot <paramref name="slot"/>.
        /// A connected client (the host included) owns the slot whose <c>actualClientId</c> is the
        /// sender AND that <paramref name="clientPlayerList"/> maps the sender to. Both are
        /// required: an unoccupied slot keeps actualClientId 0, which is also the host's id.
        /// </summary>
        /// <param name="slotOwnerClientId">The slot's <c>NetworkObject.OwnerClientId</c>, or null when unreadable.</param>
        internal static bool SenderOwnsSlot(
            ulong senderClientId,
            ulong serverClientId,
            int slot,
            ulong slotActualClientId,
            ulong? slotOwnerClientId,
            IReadOnlyDictionary<ulong, int> clientPlayerList)
        {
            if (clientPlayerList == null || slot < 0)
                return false;

            if (slotActualClientId == senderClientId
                && clientPlayerList.TryGetValue(senderClientId, out int mapped)
                && mapped == slot)
            {
                return true;
            }

            return IsServerDummyClaim(senderClientId, serverClientId, slot, slotActualClientId, slotOwnerClientId, clientPlayerList);
        }

        /// <summary>
        /// Accepts the server for any server-owned slot whose actualClientId is not a connected
        /// client's; it exists for the host dummy (a spare slot the server marks in use with no client
        /// behind it). A client sender never passes.
        /// </summary>
        private static bool IsServerDummyClaim(
            ulong senderClientId,
            ulong serverClientId,
            int slot,
            ulong slotActualClientId,
            ulong? slotOwnerClientId,
            IReadOnlyDictionary<ulong, int> clientPlayerList)
        {
            if (senderClientId != serverClientId || slotOwnerClientId != serverClientId)
                return false;

            if (!clientPlayerList.TryGetValue(slotActualClientId, out int listed))
                return true;

            // The server's own entry names its real slot (0); the dummy sits in another one.
            return slotActualClientId == serverClientId && listed != slot;
        }
    }
}
