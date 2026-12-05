using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    public enum BodyChannel
    {
        Hits,
        Finisher,
        Creature
    }

    /// <summary>
    /// One global FIFO registry for every blood decal this system spawns.
    ///
    /// World decals live for the whole round under a single cap (oldest recycled first).
    /// Body decals are capped per owner and channel. Player decals survive healing on purpose;
    /// all channels for that player are cleared by respawn (PlayerControllerB.ResetPlayerBloodObjects)
    /// or round end.
    ///
    /// Event-driven: nothing here ticks. Recycling hands the evicted decal to
    /// <see cref="BloodFXDecalFade"/> so it dissolves out rather than popping, and that is
    /// the only part of decal lifetime that runs per frame. An evicted decal leaves its queue
    /// immediately, so time spent mid-fade never counts against the cap.
    ///
    /// Lifecycle resets (respawn, round end) still let go outright — those are not evictions
    /// and should not leave blood fading on a body that no longer exists. Everything let go goes
    /// to <see cref="BloodFXDecalBank.Return"/> (#1301 G4): a decal the bank made is kept for reuse
    /// up to its prefab's cap, anything else is destroyed as before.
    ///
    /// The ordinary player Hits store (#1301) is int-keyed on the player and holds each wound with
    /// its optional first-person mirror (<see cref="BloodFXWoundQueue{T}"/>): a mirror is evicted,
    /// faded and cleared with its wound and never takes a cap slot. Wounds that moved onto a corpse
    /// stay in their player's store; when something destroys the corpse they are pruned on the next
    /// count or registration, so a destroyed wound never holds a cap slot.
    ///
    /// Death pools (#1301) have their own bounded FIFO (<see cref="BloodFXPoolRegistry{T}"/>, cap
    /// 16): splatter and footprints can never evict them, and each pool's visual and metadata are
    /// added and removed together. Footprints are not in this registry at all.
    /// </summary>
    public static class BloodFXDecalRegistry
    {
        private const int BodyChannelCount = 3;

        /// <summary>Config fallback for the player wound cap before the config is bound.</summary>
        private const int DefaultBodyWoundCap = 8;

        private static readonly Queue<GameObject> WorldDecals = new Queue<GameObject>(64);
        private static readonly Dictionary<int, BloodFXWoundQueue<GameObject>> BodyDecals = new Dictionary<int, BloodFXWoundQueue<GameObject>>(8);
        private static readonly Dictionary<long, Queue<GameObject>> BodyChannelDecals = new Dictionary<long, Queue<GameObject>>(8);
        private static readonly BloodFXPoolRegistry<GameObject> PoolDecals = new BloodFXPoolRegistry<GameObject>();

        // Scratch for everything a wound queue hands back. Event-driven and single-threaded, and
        // always emptied before the call that filled it returns.
        private static readonly List<GameObject> Released = new List<GameObject>(16);
        private static readonly System.Predicate<GameObject> IsDestroyed = decal => decal == null;

        /// <summary>Most wounds one player carries ("Max Blood On Each Player").</summary>
        internal static int BodyWoundCap => Mathf.Max(0, BloodFXBootstrap.BodyDecalCap?.Value ?? DefaultBodyWoundCap);

        /// <summary>World decals still standing; one something else destroyed is not counted.</summary>
        internal static int WorldCount
        {
            get
            {
                int live = 0;
                foreach (GameObject decal in WorldDecals)
                {
                    if (decal != null)
                        live++;
                }

                return live;
            }
        }

        /// <summary>Pools whose visual still stands; one a scene unload took is not counted.</summary>
        internal static int PoolCount
        {
            get
            {
                int live = 0;
                for (int i = 0; i < PoolDecals.Count; i++)
                {
                    if (PoolDecals.VisualAt(i) != null)
                        live++;
                }

                return live;
            }
        }

        /// <summary>Pool metadata with visuals, oldest first. Read it; change it only through this class.</summary>
        internal static BloodFXPoolRegistry<GameObject> Pools => PoolDecals;

        internal static void RegisterWorldDecal(GameObject decal)
        {
            if (decal == null)
                return;

            int cap = Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48);
            if (cap == 0)
            {
                BloodFXDecalBank.Return(decal);
                return;
            }

            WorldDecals.Enqueue(decal);
            while (WorldDecals.Count > cap)
            {
                GameObject oldest = WorldDecals.Dequeue();
                if (oldest != null)
                    BloodFXDecalFade.Begin(oldest);
            }
        }

        /// <summary>
        /// Register one blood pool (#1301): <paramref name="localPosition"/> is rigid-local to
        /// <paramref name="parent"/>'s frame and <paramref name="createdAt"/> is on the footprint clock.
        /// Past the cap the oldest pool's metadata goes at once and its visual dissolves out.
        /// </summary>
        internal static void RegisterPool(
            GameObject visual, BloodFXPoolParent parent, Vector3 localPosition, float radius, double createdAt)
        {
            if (visual == null)
                return;

            PoolDecals.Add(visual, parent, localPosition.x, localPosition.y, localPosition.z, radius, createdAt, Released);
            for (int i = 0; i < Released.Count; i++)
            {
                GameObject evicted = Released[i];
                if (evicted != null)
                    BloodFXDecalFade.Begin(evicted);
            }

            Released.Clear();
        }

        /// <summary>Forget pools whose visual something else destroyed (a scene unload took it).</summary>
        internal static void PrunePools()
        {
            if (PoolDecals.RemoveWhere(IsDestroyed, Released) > 0)
                Released.Clear();
        }

        /// <summary>Let go of every pool visual and forget every pool.</summary>
        internal static void ClearPools()
        {
            PoolDecals.Drain(Released);
            ReturnReleased();
        }

        /// <summary>
        /// Produce a stable queue key for one owner's independent decal channel. Unity instance IDs
        /// are 32-bit; supplemental channels occupy a marked 64-bit namespace so no owner ID can
        /// collide with them. The ordinary hit channel deliberately remains the raw owner ID so the
        /// established player body-decal path is byte-for-byte unchanged.
        /// </summary>
        public static long ChannelFor(int ownerKey, BodyChannel channel)
        {
            if (channel == BodyChannel.Hits)
                return ownerKey;

            const long SupplementalChannelMarker = 1L << 62;
            return SupplementalChannelMarker
                   | ((long)(uint)ownerKey << 8)
                   | (byte)channel;
        }

        /// <summary>
        /// Register one player wound and its optional first-person <paramref name="mirror"/> under the
        /// player's Hits key. Oldest wounds past the cap dissolve out together with their mirrors.
        /// </summary>
        internal static void RegisterBodyWound(int playerKey, GameObject wound, GameObject mirror)
        {
            if (wound == null)
            {
                if (mirror != null)
                    BloodFXDecalBank.Return(mirror);
                return;
            }

            int cap = BodyWoundCap;
            if (cap == 0)
            {
                BloodFXDecalBank.Return(wound);
                if (mirror != null)
                    BloodFXDecalBank.Return(mirror);
                return;
            }

            if (!BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> queue))
            {
                queue = new BloodFXWoundQueue<GameObject>(cap + 1);
                BodyDecals[playerKey] = queue;
            }

            PruneDestroyedWounds(queue);

            queue.Add(wound, mirror, cap, Released);
            for (int i = 0; i < Released.Count; i++)
            {
                GameObject evicted = Released[i];
                if (evicted != null)
                    BloodFXDecalFade.Begin(evicted);
            }

            Released.Clear();
        }

        internal static void RegisterBodyDecal(long channelKey, GameObject decal, int cap)
        {
            if (decal == null)
                return;

            cap = Mathf.Max(0, cap);
            if (cap == 0)
            {
                BloodFXDecalBank.Return(decal);
                return;
            }

            if (!BodyChannelDecals.TryGetValue(channelKey, out Queue<GameObject> queue))
            {
                queue = new Queue<GameObject>(cap + 1);
                BodyChannelDecals[channelKey] = queue;
            }

            queue.Enqueue(decal);
            while (queue.Count > cap)
            {
                GameObject oldest = queue.Dequeue();
                if (oldest != null)
                    BloodFXDecalFade.Begin(oldest);
            }
        }

        /// <summary>Live wounds a player carries, on their own rig or on their corpse.</summary>
        internal static int BodyCount(int playerKey)
        {
            if (!BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> queue))
                return 0;

            PruneDestroyedWounds(queue);
            return queue.Count;
        }

        public static int BodyCount(long channelKey)
        {
            return BodyChannelDecals.TryGetValue(channelKey, out Queue<GameObject> queue) ? queue.Count : 0;
        }

        /// <summary>Respawn: destroy every wound the player carries and its first-person mirror.</summary>
        internal static void ClearBody(int playerKey)
        {
            if (!BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> queue))
                return;

            queue.Drain(Released);
            ReturnReleased();
            BodyDecals.Remove(playerKey);
        }

        /// <summary>
        /// Destroy a player's first-person mirrors and keep the wounds (death: the corpse has no
        /// first-person arms, and the live arms renderer is off from here until respawn).
        /// </summary>
        internal static void DropBodyMirrors(int playerKey)
        {
            if (!BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> queue))
                return;

            queue.TakeMirrors(Released);
            ReturnReleased();
        }

        /// <summary>Append a player's live wounds, oldest first, to <paramref name="wounds"/>.</summary>
        internal static void CopyBodyWounds(int playerKey, List<GameObject> wounds)
        {
            if (!BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> queue))
                return;

            PruneDestroyedWounds(queue);
            queue.CopyWounds(wounds);
        }

        /// <summary>Destroy one wound (and its mirror) and give its cap slot back at once.</summary>
        internal static void RemoveBodyWound(int playerKey, GameObject wound)
        {
            if (!BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> queue))
                return;

            if (queue.Remove(wound, Released))
                ReturnReleased();
        }

        /// <summary>
        /// Whether a player carries any wound or Bundy finisher decal (#1843). Read every frame by the
        /// local body gate, so it neither prunes nor allocates: a destroyed entry still counts here
        /// and is skipped by <see cref="SetBodyProjectors"/>.
        /// </summary>
        internal static bool CarriesBodyDecals(int playerKey)
        {
            if (BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> wounds) && wounds.Count > 0)
                return true;

            return BodyChannelDecals.TryGetValue(ChannelFor(playerKey, BodyChannel.Finisher), out Queue<GameObject> finisher)
                   && finisher.Count > 0;
        }

        /// <summary>
        /// The local body gate (#1843): switch the projectors of a player's wounds and Bundy finisher
        /// decals on or off. With <paramref name="onlyUnder"/> set, only decals somewhere under it
        /// (the live player; a corpse never is) are switched, so corpse wounds are never gated.
        /// First-person mirrors are never touched: they are how the owner sees an arm wound.
        /// Destroyed decals are skipped. Allocation-free; called only when the gate changes.
        /// </summary>
        internal static void SetBodyProjectors(int playerKey, bool enabled, Transform onlyUnder)
        {
            if (BodyDecals.TryGetValue(playerKey, out BloodFXWoundQueue<GameObject> wounds))
            {
                for (int i = 0; i < wounds.Count; i++)
                    SetBodyProjector(wounds.WoundAt(i), enabled, onlyUnder);
            }

            if (BodyChannelDecals.TryGetValue(ChannelFor(playerKey, BodyChannel.Finisher), out Queue<GameObject> finisher))
            {
                foreach (GameObject decal in finisher)
                    SetBodyProjector(decal, enabled, onlyUnder);
            }
        }

        private static void SetBodyProjector(GameObject decal, bool enabled, Transform onlyUnder)
        {
            if (decal == null || (onlyUnder != null && !decal.transform.IsChildOf(onlyUnder)))
                return;

            BloodFXBodyDecals.SetProjectorEnabled(decal, enabled);
        }

        /// <summary>
        /// Drop entries whose wound something else destroyed: a corpse removed by
        /// <c>RagdollGrabbableObject.OnDestroy</c> or <c>ReviveDeadPlayers</c> takes its wounds with
        /// it. A surviving mirror of such a wound is destroyed too.
        /// </summary>
        private static void PruneDestroyedWounds(BloodFXWoundQueue<GameObject> queue)
        {
            if (queue.RemoveWhere(IsDestroyed, Released) > 0)
                ReturnReleased();
        }

        private static void ReturnReleased()
        {
            for (int i = 0; i < Released.Count; i++)
            {
                GameObject decal = Released[i];
                if (decal != null)
                    BloodFXDecalBank.Return(decal);
            }

            Released.Clear();
        }

        /// <summary>Clear every supplemental body-decal channel owned by one object.</summary>
        internal static void ClearSupplementalBodyChannels(int ownerKey)
        {
            for (int channel = 1; channel < BodyChannelCount; channel++)
                ClearBodyChannel(ChannelFor(ownerKey, (BodyChannel)channel));
        }

        public static void ClearBodyChannel(long channelKey)
        {
            if (!BodyChannelDecals.TryGetValue(channelKey, out Queue<GameObject> queue))
                return;

            while (queue.Count > 0)
            {
                GameObject decal = queue.Dequeue();
                if (decal != null)
                    BloodFXDecalBank.Return(decal);
            }

            BodyChannelDecals.Remove(channelKey);
        }

        internal static void ClearWorld()
        {
            while (WorldDecals.Count > 0)
            {
                GameObject decal = WorldDecals.Dequeue();
                if (decal != null)
                    BloodFXDecalBank.Return(decal);
            }
        }

        /// <summary>Round clear (ship in orbit, revive, disconnect): drop everything this system placed.</summary>
        internal static void ClearAll()
        {
            ClearWorld();
            ClearPools();
            BloodFXDecalFade.ClearAll();

            foreach (KeyValuePair<int, BloodFXWoundQueue<GameObject>> entry in BodyDecals)
            {
                entry.Value.Drain(Released);
                ReturnReleased();
            }

            BodyDecals.Clear();

            foreach (KeyValuePair<long, Queue<GameObject>> entry in BodyChannelDecals)
            {
                Queue<GameObject> queue = entry.Value;
                while (queue.Count > 0)
                {
                    GameObject decal = queue.Dequeue();
                    if (decal != null)
                        BloodFXDecalBank.Return(decal);
                }
            }

            BodyChannelDecals.Clear();
        }
    }
}
