using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The killers a gib rule can name (#1414). Fixed table; the index order is the wire order of
    /// the source rules, so entries are only ever appended: Policy.v3 to Policy.v6 carry the first
    /// <see cref="V3SourceCount"/> rows, Policy.v7 every row. Plain BCL.
    ///
    /// <para>A source key names the killer of one death: a vanilla killer's key below (tagged by
    /// <c>BloodFXGibSources</c>) or any valid key a creature mod passes to
    /// <c>BloodFXGibApi.RequestGib</c>. A key the table does not register follows the
    /// <see cref="CreatureModIndex"/> rule; so do <c>SpikeTrap</c> and <c>Barber</c>, the sources
    /// #1571 retired in favour of the velocity rules.</para>
    ///
    /// <para>Policy.v2 keeps BloodVFX 1.1.0's eight source slots (<see cref="V2SlotCount"/>): a
    /// retired source's slot is written Off and read past, so a 1.1.0 peer still decodes it and
    /// keeps that killer's deaths vanilla.</para>
    /// </summary>
    internal static class BloodFXGibSourceTable
    {
        internal const int Count = 7;

        /// <summary>The source rows Policy.v3 to Policy.v6 carry (the table before Earth Leviathan).</summary>
        internal const int V3SourceCount = 6;

        internal const int JesterIndex = 0;
        internal const int GhostGirlIndex = 1;
        internal const int EyelessDogIndex = 2;
        internal const int ForestGiantIndex = 3;
        internal const int CadaverBloomIndex = 4;

        /// <summary>The rule every unregistered source key follows ("Modded Creature Death Effect").</summary>
        internal const int CreatureModIndex = 5;

        internal const int EarthLeviathanIndex = 6;

        /// <summary>Longest source key, in bytes (keys are ASCII, so also in chars).</summary>
        internal const int MaxKeyBytes = 32;

        /// <summary>How many source slots Policy.v2 carries (BloodVFX 1.1.0's table).</summary>
        internal const int V2SlotCount = 8;

        private static readonly string[] Keys =
        {
            "Jester", "GhostGirl", "EyelessDog", "ForestGiant", "CadaverBloom", "CreatureMod", "EarthLeviathan"
        };

        private static readonly string[] ConfigNames =
        {
            "Jester", "Ghost Girl", "Eyeless Dog", "Forest Giant", "Cadaver Bloom", "Modded Creature", "Earth Leviathan"
        };

        private static readonly BloodFXGibKind[] DefaultKinds =
        {
            BloodFXGibKind.Full,
            BloodFXGibKind.Full,
            BloodFXGibKind.Tear,
            BloodFXGibKind.Spill,
            BloodFXGibKind.Spill,
            BloodFXGibKind.Full,
            BloodFXGibKind.Spill
        };

        // Off (None) is always allowed; it is added in AllowedMask.
        private static readonly BloodFXGibKind[][] AllowedKinds =
        {
            new[] { BloodFXGibKind.Full },
            new[] { BloodFXGibKind.Full },
            new[] { BloodFXGibKind.Tear },
            new[] { BloodFXGibKind.Spill },
            new[] { BloodFXGibKind.Spill },
            new[] { BloodFXGibKind.Full },
            new[] { BloodFXGibKind.Spill }
        };

        // Policy.v2 slot -> table index, in 1.1.0's wire order; -1 is a retired source (Spike Trap
        // at slot 0, Barber at slot 3).
        private static readonly int[] V2SlotIndices =
        {
            -1, JesterIndex, GhostGirlIndex, -1, EyelessDogIndex, ForestGiantIndex, CadaverBloomIndex, CreatureModIndex
        };

        // The kinds 1.1.0 allowed in a retired slot (Off included): Spike Trap Full, Barber Full or Split.
        private static readonly byte[] V2RetiredAllowedMasks =
        {
            (byte)(BloodFXGibKinds.Bit(BloodFXGibKind.None) | BloodFXGibKinds.Bit(BloodFXGibKind.Full)),
            0,
            0,
            (byte)(BloodFXGibKinds.Bit(BloodFXGibKind.None) | BloodFXGibKinds.Bit(BloodFXGibKind.Full) | BloodFXGibKinds.Bit(BloodFXGibKind.Split)),
            0,
            0,
            0,
            0
        };

        private static readonly byte[] AllowedMasks = BuildAllowedMasks();

        /// <summary>The wire and API spelling of the source at <paramref name="index"/>.</summary>
        internal static string Key(int index)
        {
            return Keys[index];
        }

        /// <summary>The spelling in the config key names ("&lt;ConfigName&gt; Death Effect").</summary>
        internal static string ConfigName(int index)
        {
            return ConfigNames[index];
        }

        /// <summary>The kinds the source's rule may select, as kind bits. Off (None, bit 0) is always set.</summary>
        internal static byte AllowedMask(int index)
        {
            return AllowedMasks[index];
        }

        internal static BloodFXGibKind DefaultKind(int index)
        {
            return DefaultKinds[index];
        }

        internal static bool Allows(int index, BloodFXGibKind kind)
        {
            return (AllowedMask(index) & BloodFXGibKinds.Bit(kind)) != 0;
        }

        /// <summary>The table index Policy.v2's slot <paramref name="slot"/> carries, or -1 for a retired source.</summary>
        internal static int V2SlotIndex(int slot)
        {
            return V2SlotIndices[slot];
        }

        /// <summary>
        /// Whether Policy.v2's slot <paramref name="slot"/> may hold <paramref name="kind"/>: its
        /// source's kinds, or for a retired slot the kinds BloodVFX 1.1.0 allowed there.
        /// </summary>
        internal static bool V2SlotAllows(int slot, BloodFXGibKind kind)
        {
            int index = V2SlotIndices[slot];
            return index >= 0 ? Allows(index, kind) : (V2RetiredAllowedMasks[slot] & BloodFXGibKinds.Bit(kind)) != 0;
        }

        /// <summary>The registered source whose key equals <paramref name="key"/>, ignoring case.</summary>
        internal static bool TryFind(string key, out int index)
        {
            if (key != null)
            {
                for (int i = 0; i < Count; i++)
                {
                    if (string.Equals(Keys[i], key, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        return true;
                    }
                }
            }

            index = -1;
            return false;
        }

        /// <summary>The rule a source key follows: its own when registered, otherwise <see cref="CreatureModIndex"/>.</summary>
        internal static int RuleIndexFor(string sourceKey)
        {
            return TryFind(sourceKey, out int index) ? index : CreatureModIndex;
        }

        /// <summary>1 to <see cref="MaxKeyBytes"/> characters, each one of A-Z, a-z, 0-9, '.', '_' or '-'.</summary>
        internal static bool IsValidKey(string key)
        {
            if (key == null || key.Length == 0 || key.Length > MaxKeyBytes)
                return false;

            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                bool valid = (c >= 'A' && c <= 'Z')
                    || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '.'
                    || c == '_'
                    || c == '-';
                if (!valid)
                    return false;
            }

            return true;
        }

        /// <summary>A registered key in the table's spelling; a retired key as <see cref="CreatureModIndex"/>'s key; any other key as given.</summary>
        internal static string Canonical(string key)
        {
            if (TryFind(key, out int index))
                return Keys[index];

            // #1571: a 1.1.0 host still has Barber/SpikeTrap rules, so the claim must carry the key the owner resolved (CreatureMod).
            if (string.Equals(key, "SpikeTrap", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "Barber", StringComparison.OrdinalIgnoreCase))
                return Keys[CreatureModIndex];

            return key;
        }

        private static byte[] BuildAllowedMasks()
        {
            var masks = new byte[Count];
            for (int i = 0; i < Count; i++)
            {
                byte mask = BloodFXGibKinds.Bit(BloodFXGibKind.None);
                BloodFXGibKind[] kinds = AllowedKinds[i];
                for (int k = 0; k < kinds.Length; k++)
                    mask |= BloodFXGibKinds.Bit(kinds[k]);
                masks[i] = mask;
            }

            return masks;
        }
    }
}
