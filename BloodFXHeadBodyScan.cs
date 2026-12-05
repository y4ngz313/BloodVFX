using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The scan node the grabbable head (#1301) shows on the scanner: what its header says and how the
    /// <c>ScanNode</c> child under the head's root is set up. Plain BCL so the regression suite
    /// executes the same rules the template and <c>BloodFXHeadBodyScanNode</c> use.
    ///
    /// <para><b>Vanilla values.</b> Read offline from the shipped <c>PlayerRagdoll</c> prefab
    /// (sharedassets3.assets, child <c>PlayerRagdoll/ScanNode</c>): layer 22 <c>ScanNode</c>, tag
    /// Untagged, active, local scale 0.563, a solid enabled BoxCollider of size 1 centred on it, and
    /// ScanNodeProperties nodeType 1, minRange 2, maxRange 10, requiresLineOfSight on,
    /// creatureScanID -1, scrapValue 0. The head copies them; the body's node also carries a
    /// kinematic Rigidbody for its ragdoll, which the head (like vanilla scrap) does not need.</para>
    ///
    /// <para><b>Scanned.</b> HUDManager sphere-casts mask 4194304 (layer 22) and reads
    /// ScanNodeProperties from the hit collider's own GameObject (HUDManager.cs:1890, 1901, 1912),
    /// so the collider and the properties share the child.</para>
    ///
    /// <para><b>Hidden while carried.</b> The child is in the template, so GrabbableObject.Start lists
    /// its collider among the prop colliders (GrabbableObject.cs:112) and EnablePhysics turns it off
    /// for a grab, a pocket or a hoarder bug's grab and on again for a drop (:220-229), as for every
    /// vanilla item, unless its tag is one EnablePhysics skips.</para>
    /// </summary>
    internal static class BloodFXHeadBodyScan
    {
        internal const string ChildName = "ScanNode";

        /// <summary>The header before (or without) the dead player's name.</summary>
        internal const string UnnamedHeader = "Head";

        internal const string SubText = "Body";

        internal const string LayerName = "ScanNode";

        /// <summary>The <c>ScanNode</c> layer's index in the shipped TagManager.</summary>
        internal const int LayerFallback = 22;

        /// <summary>HUDManager's scan sphere-cast mask (HUDManager.cs:1890).</summary>
        internal const int HudScanMask = 4194304;

        internal const string ChildTag = "Untagged";

        // The vanilla body node's ScanNodeProperties.
        internal const int NodeType = 1;
        internal const int MinRange = 2;
        internal const int MaxRange = 10;
        internal const bool RequiresLineOfSight = true;
        internal const int CreatureScanId = -1;

        /// <summary>The body node's local scale; its BoxCollider is a unit cube centred on it.</summary>
        internal const float NodeScale = 0.563f;

        /// <summary>Tags whose colliders GrabbableObject.EnablePhysics leaves alone (GrabbableObject.cs:220-229).</summary>
        private static readonly string[] EnablePhysicsSkippedTags = { "InteractTrigger", "DoNotSet", "Enemy" };

        /// <summary>"Head of <i>name</i>", or <see cref="UnnamedHeader"/> while the name is unknown.</summary>
        internal static string Header(string username)
        {
            return string.IsNullOrWhiteSpace(username) ? UnnamedHeader : "Head of " + username.Trim();
        }

        /// <summary>
        /// The name of the player in <paramref name="slot"/>, or null for a slot outside
        /// <paramref name="players"/> or an empty entry.
        /// </summary>
        internal static string NameAt<TPlayer>(int slot, IReadOnlyList<TPlayer> players, Func<TPlayer, string> nameOf)
            where TPlayer : class
        {
            if (players == null || slot < 0 || slot >= players.Count)
                return null;

            TPlayer player = players[slot];
            return player != null ? nameOf(player) : null;
        }

        /// <summary>
        /// True when the header must be rewritten: the slot's name differs from the one last applied.
        /// The same string instance answers without comparing characters.
        /// </summary>
        internal static bool NeedsRefresh(string appliedName, string currentName)
        {
            return !ReferenceEquals(appliedName, currentName) && !string.Equals(appliedName, currentName, StringComparison.Ordinal);
        }

        /// <summary>The layer the child goes on: the named layer, or the shipped index if the name does not resolve.</summary>
        internal static int ResolveLayer(int namedLayer)
        {
            return namedLayer >= 0 && namedLayer < 32 ? namedLayer : LayerFallback;
        }

        /// <summary>True when HUDManager's scan sphere-cast hits <paramref name="layer"/>.</summary>
        internal static bool HudScanHits(int layer)
        {
            return layer >= 0 && layer < 32 && (HudScanMask & (1 << layer)) != 0;
        }

        /// <summary>True when EnablePhysics toggles a collider with this tag, so a carried head hides its node.</summary>
        internal static bool EnablePhysicsToggles(string tag)
        {
            return Array.IndexOf(EnablePhysicsSkippedTags, tag) < 0;
        }
    }
}
