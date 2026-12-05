using System;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Tells a vanilla RPC method's execute stage from its send stage (#1301).
    ///
    /// NGO-woven RPC methods are entered twice on the host: once in the send stage (the server
    /// half of the matching ServerRpc calls the ClientRpc method, which only serialises and
    /// returns) and once more in the execute stage, when the host's own delivery runs the body.
    /// A Harmony patch on the method sees both. Only the execute stage is the event actually
    /// happening on this machine, so RPC patches read <c>NetworkBehaviour.__rpc_exec_stage</c>
    /// in their prefix (the RPC body resets it before returning) and act only on execute.
    ///
    /// The field and its enum are protected NGO internals (this assembly does not publicise
    /// Unity.Netcode), so they are bound once through a Harmony field ref: no per-call allocation.
    /// The member is resolved BY NAME (<c>Execute</c>) rather than by number because NGO
    /// renumbered that enum between releases.
    /// </summary>
    internal static class BloodFXRpcStage
    {
        private const string StageFieldName = "__rpc_exec_stage";
        private const string ExecuteMemberName = "Execute";

        private static AccessTools.FieldRef<NetworkBehaviour, int> _stage;
        private static int _execute;
        private static bool _resolved;

        /// <summary>
        /// True when <paramref name="behaviour"/>'s RPC body is running as a delivered call on this
        /// machine. Fails open (true) when the field cannot be bound: every caller also carries its
        /// own time-window dedupe, which is how these patches behaved before the stage was read.
        /// </summary>
        internal static bool IsExecuting(NetworkBehaviour behaviour)
        {
            if (!_resolved)
                Resolve();

            if (_stage == null || behaviour == null)
                return true;

            return _stage(behaviour) == _execute;
        }

        /// <summary>
        /// False when the stage field could not be bound, so <see cref="IsExecuting"/> fails open and a
        /// host-side RPC patch also runs in the send stage, before that stage's work has happened.
        /// </summary>
        internal static bool IsBound
        {
            get
            {
                if (!_resolved)
                    Resolve();

                return _stage != null;
            }
        }

        private static void Resolve()
        {
            _resolved = true;

            try
            {
                FieldInfo field = AccessTools.Field(typeof(NetworkBehaviour), StageFieldName);
                Type stageType = field != null ? field.FieldType : null;
                if (stageType == null
                    || !stageType.IsEnum
                    || Enum.GetUnderlyingType(stageType) != typeof(int)
                    || !Enum.IsDefined(stageType, ExecuteMemberName))
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        "[Y4NGZCompany.BloodFX] NetworkBehaviour." + StageFieldName + " ('" + ExecuteMemberName
                        + "') not found; host-side RPC patches fall back to their time-window dedupe.");
                    return;
                }

                _execute = Convert.ToInt32(Enum.Parse(stageType, ExecuteMemberName), CultureInfo.InvariantCulture);
                _stage = AccessTools.FieldRefAccess<NetworkBehaviour, int>(field);
            }
            catch (Exception ex)
            {
                _stage = null;
                BloodFXBootstrap.Log?.LogWarning(
                    "[Y4NGZCompany.BloodFX] Could not bind NetworkBehaviour." + StageFieldName
                    + "; host-side RPC patches fall back to their time-window dedupe. " + ex.Message);
            }
        }
    }
}
