using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What a Partial, Split or Tear death does to the victim's ragdoll on one peer (#1414 S2,
    /// D-e, D-h). Every BloodFX peer, the host included, runs it on its own copy of the corpse;
    /// nothing here is networked or touches player state.
    ///
    /// <para><b>Tear.</b> The limb's bone chain (<see cref="BloodFXGibPartialRig.PlanTear"/>) is
    /// hidden in place: the chain root's <c>localScale</c> goes to zero, every Rigidbody in the
    /// chain turns kinematic with <c>detectCollisions</c> off, every Collider in it is disabled,
    /// and every Joint on the chain or connected to it is destroyed (a kinematic arm still
    /// jointed to the torso would freeze the corpse). The pose and the velocity are read first,
    /// so the piece that replaces the limb starts where the limb was. A chain that holds
    /// <c>bodyParts[5]</c> (the pin of the dog, the jester, the spike trap and the grab) or the
    /// body's current <c>attachedLimb</c> is never torn; that tear is skipped (Debug). The
    /// corpse's <c>bodyParts</c>, <c>attachedTo</c>, <c>attachedLimb</c> and
    /// <c>matchPositionExactly</c> are never written.</para>
    ///
    /// <para><b>Held off.</b> Vanilla <c>DeadBodyInfo.SetBodyPartsKinematic</c> (DeadBodyInfo.cs:498-517)
    /// and <c>EnableCollisionOnBodyParts</c> (:482-488, every bodyPart's first Collider, on
    /// un-pin at :386) would wake a torn chain; their postfixes call <see cref="Reapply"/>, which
    /// switches the remembered chains off again. Torn corpses are remembered by instance until
    /// destroyed or the round clears.</para>
    ///
    /// <para><b>Effects.</b> <see cref="BloodFXGibPartialApply"/> decides from the message and the
    /// ragdoll's own variant (<see cref="BloodFXGibPartialVariants.Classify"/>): a piece per
    /// torn limb, a limb spurt at the joint the limb left, the head piece and spurt at the neck
    /// of a head-gone ragdoll, only the spurt on a head-burst one, the head crush's blast at the
    /// neck (<see cref="BloodFXDirector.PlayHeadBurst"/>, aimed by the message's death velocity),
    /// and the waist blood and chunks of a split body.</para>
    /// </summary>
    internal static class BloodFXGibPartialBody
    {
        // Vanilla's universal pin limb (MouthDogAI.cs:845, RagdollGrabbableObject.cs:157-159).
        internal const int PinBodyPart = 5;

        private const string HeadFallbackBone = "spine.003";
        private const string WaistBone = "spine.001";
        private const string WaistFallbackBone = "spine";

        // Seeded spread, rad/s and m/s per axis: a torn limb turns a little, split chunks fly apart.
        private const float LimbSpin = 3f;
        private const float ChunkSpin = 8f;
        private const float ChunkSpread = 1.5f;
        private const float ChunkOffset = 0.08f;

        private const uint LimbSalt = 0x9E3779B9u;
        private const uint ChunkSalt = 0x7F4A7C15u;

        private static readonly List<TornBody> Torn = new List<TornBody>(4);
        private static readonly List<int> ChainBones = new List<int>(16);
        private static readonly List<int> ChainBodyParts = new List<int>(8);
        private static readonly List<Collider> ColliderScratch = new List<Collider>(4);
        private static readonly List<Joint> JointScratch = new List<Joint>(2);

        /// <summary>
        /// A GibPartial message whose slot's ragdoll is ready (<c>DeadBodyInfo.Start</c> ran): a
        /// Partial's limb, a Split's waist, or a Replay's silent hide.
        /// </summary>
        internal static void ApplyMessage(DeadBodyInfo body, in BloodFXGibPartialMessage message)
        {
            if (body == null || body.deactivated)
                return;

            BloodFXGibRagdollVariant variant = BloodFXGibPartialVariants.Classify(body.gameObject.name);
            BloodFXGibPartialActions actions = BloodFXGibPartialApply.Decide(message, variant);
            if (actions.IsNone)
            {
                BloodFXBootstrap.Trace(
                    $"GibPartial: death #{message.DeathId} ({message.Kind}{(message.Replay ? ", replay" : "")}) needs nothing on ragdoll '{body.gameObject.name}'.");
                return;
            }

            Perform(body, message, message.Limbs, actions, ToVector(message.Velocity), false);
        }

        /// <summary>One dog tear the timeline fired; the torn piece leaves with the jaw's velocity.</summary>
        internal static void ApplyDogTear(DeadBodyInfo body, in BloodFXGibPartialMessage plan, BloodFXGibDogTearEvent tear, Vector3 jawVelocity)
        {
            if (body == null || body.playerScript == null)
            {
                BloodFXBootstrap.Trace($"GibPartial: dog tear {tear.Limb} of death #{plan.DeathId} found no ready ragdoll; skipped.");
                return;
            }

            BloodFXGibRagdollVariant variant = BloodFXGibPartialVariants.Classify(body.gameObject.name);
            BloodFXGibPartialActions actions = BloodFXGibPartialApply.DecideTear(tear, variant);
            if (!actions.IsNone)
                Perform(body, plan, tear.Limb, actions, jawVelocity, true);
        }

        /// <summary>
        /// One impact tear (#1571 Track B), host-decided: the torn piece leaves with the message's
        /// velocity, the same on every peer, not this peer's own rigidbody's.
        /// </summary>
        internal static void ApplyImpactTear(DeadBodyInfo body, in BloodFXGibTear tear)
        {
            if (body == null || body.playerScript == null || body.deactivated)
            {
                BloodFXBootstrap.Trace($"GibTear: impact tear {tear.Limb} of death #{tear.DeathId} found no ready ragdoll; skipped.");
                return;
            }

            BloodFXGibRagdollVariant variant = BloodFXGibPartialVariants.Classify(body.gameObject.name);
            BloodFXGibPartialActions actions = BloodFXGibPartialApply.DecideImpactTear(tear.Limb, variant);
            if (actions.IsNone)
            {
                BloodFXBootstrap.Trace($"GibTear: death #{tear.DeathId}'s {tear.Limb} needs nothing on ragdoll '{body.gameObject.name}'.");
                return;
            }

            Perform(body, tear.AsPartialPlan(), tear.Limb, actions, ToVector(tear.Velocity), true);
        }

        /// <summary>The limbs this peer already hid on <paramref name="body"/> (any cause); None for a corpse never torn.</summary>
        internal static BloodFXGibPartialLimb TornLimbsOf(DeadBodyInfo body)
        {
            if ((object)body == null)
                return BloodFXGibPartialLimb.None;

            int id = body.GetInstanceID();
            for (int i = 0; i < Torn.Count; i++)
            {
                if (Torn[i].InstanceId == id && Torn[i].Body != null)
                    return Torn[i].TornLimbs;
            }

            return BloodFXGibPartialLimb.None;
        }

        /// <summary>
        /// From the <c>SetBodyPartsKinematic</c> and <c>EnableCollisionOnBodyParts</c> postfixes:
        /// the torn chains of <paramref name="body"/> go kinematic, collisionless and collider-off
        /// again. Destroyed corpses are forgotten on the way.
        /// </summary>
        internal static void Reapply(DeadBodyInfo body)
        {
            if ((object)body == null || Torn.Count == 0)
                return;

            int id = body.GetInstanceID();
            for (int i = Torn.Count - 1; i >= 0; i--)
            {
                TornBody torn = Torn[i];
                if (torn.Body == null)
                {
                    Torn.RemoveAt(i);
                    continue;
                }

                if (torn.InstanceId != id)
                    continue;

                for (int c = 0; c < torn.Chains.Count; c++)
                    Hold(torn.Chains[c]);
            }
        }

        /// <summary>Round clear and session reset: every remembered corpse is forgotten.</summary>
        internal static void Clear()
        {
            Torn.Clear();
        }

        // ------------------------------------------------------------------ apply

        private static void Perform(
            DeadBodyInfo body,
            in BloodFXGibPartialMessage message,
            BloodFXGibPartialLimb woundLimbs,
            in BloodFXGibPartialActions actions,
            Vector3 velocity,
            bool velocityIsGiven)
        {
            long performStart = BloodFXGibFrameCost.Begin();
            TornBody torn = Track(body);
            bool shareOpen = false;
            int hidden = 0;
            int pieces = 0;
            int spurts = 0;

            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                var limb = (BloodFXGibPartialLimb)(1 << bit);
                if ((woundLimbs & limb) == 0)
                    continue;

                bool hide = (actions.HideLimbs & limb) != 0;
                bool piece = (actions.PieceLimbs & limb) != 0;
                bool blood = actions.Blood && !actions.BloodAtWaist;
                if (!hide && !piece && !blood)
                    continue;

                Transform anchor;
                Vector3 pieceVelocity;
                if (hide)
                {
                    // A limb already gone (an impact before the Partial, or the other way round)
                    // is never hidden or thrown twice.
                    if ((torn.TornLimbs & limb) != 0)
                    {
                        BloodFXBootstrap.Trace(
                            $"GibPartial: death #{message.DeathId}'s {limb} is already off ragdoll '{body.gameObject.name}'; skipped.");
                        continue;
                    }

                    // Both pins resolve to the slot Track tagged for that Rigidbody (its first
                    // bodyParts slot), so a bodyParts array that repeats a Rigidbody cannot hide the pin.
                    int pin = PinBodyPartIndex(body);
                    int attached = BodyPartIndexOf(body, body.attachedLimb);
                    BloodFXGibTearPlanResult result = BloodFXGibPartialRig.PlanTear(
                        torn.Bones, limb, pin, attached, ChainBones, ChainBodyParts, out int anchorBone, out int velocityBodyPart);
                    if (result != BloodFXGibTearPlanResult.Planned)
                    {
                        BloodFXBootstrap.Trace(
                            $"GibPartial: death #{message.DeathId} keeps its {limb} on ragdoll '{body.gameObject.name}' ({result}).");
                        continue;
                    }

                    anchor = torn.Transforms[anchorBone];
                    pieceVelocity = velocityIsGiven ? velocity : BodyPartVelocity(body, velocityBodyPart, velocity);
                }
                else
                {
                    // A head variant already lacks the head: its piece and blood leave from the neck.
                    anchor = FindBone(torn, BloodFXGibPartialLimbs.RootBoneName(limb));
                    if (anchor == null && limb == BloodFXGibPartialLimb.Head)
                        anchor = FindBone(torn, HeadFallbackBone);
                    if (anchor == null)
                    {
                        BloodFXBootstrap.Trace(
                            $"GibPartial: death #{message.DeathId} found no {limb} bone on ragdoll '{body.gameObject.name}'; skipped.");
                        continue;
                    }

                    pieceVelocity = velocityIsGiven ? velocity : NearestBodyVelocity(anchor, velocity);
                }

                // Read before the hide: a zero-scaled chain collapses onto its root.
                Vector3 position = anchor.position;
                Quaternion rotation = anchor.rotation;
                Vector3 outward = Outward(anchor, body.transform.up);
                if (hide)
                {
                    Hide(torn, body, anchor);
                    torn.TornLimbs |= limb;
                    hidden++;
                }

                if (piece)
                {
                    OpenShare(message.DeathId, ref shareOpen);
                    uint seed = LimbSeed(message.Seed, limb);
                    if (BloodFXGibPieces.SpawnLoose(
                            BloodFXGibPartialLimbs.PieceCategory(limb), message.DeathId, seed, position, rotation, pieceVelocity,
                            SeededVector(seed, LimbSpin), message.LifetimeSeconds, message.SuitId))
                    {
                        pieces++;
                    }
                }

                if (blood)
                {
                    // The joint the limb left is the stump on its parent's side.
                    if (actions.HeadBurst)
                        BloodFXDirector.PlayHeadBurst(body, position, outward, velocity);
                    else
                        BloodFXDirector.PlayLimbSpurt(body.transform, position, outward, false);
                    spurts++;
                }
            }

            if (actions.BloodAtWaist || actions.ChunkCount > 0)
            {
                Transform waist = FindBone(torn, WaistBone);
                if (waist == null)
                    waist = FindBone(torn, WaistFallbackBone);
                if (waist == null)
                    waist = body.transform;

                Vector3 origin = waist.position;
                if (actions.Blood)
                {
                    BloodFXDirector.PlayLimbSpurt(body.transform, origin, velocity.sqrMagnitude > 0.01f ? velocity : body.transform.up, true);
                    spurts++;
                }

                for (int i = 0; i < actions.ChunkCount; i++)
                {
                    OpenShare(message.DeathId, ref shareOpen);
                    uint seed = BloodFXGibRoll.Mix(message.Seed ^ unchecked((uint)(i + 1) * ChunkSalt));
                    Vector3 offset = SeededVector(seed ^ 0x0F0Fu, ChunkOffset);
                    Quaternion spinFrom = Quaternion.Euler(SeededVector(seed ^ 0xF0F0u, 180f));
                    if (BloodFXGibPieces.SpawnLoose(
                            BloodFXGibCategory.Chunk, message.DeathId, seed, origin + offset, spinFrom,
                            velocity + SeededVector(seed, ChunkSpread), SeededVector(seed ^ 0x5A5Au, ChunkSpin),
                            message.LifetimeSeconds, message.SuitId))
                    {
                        pieces++;
                    }
                }
            }

            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.PartialApply, performStart);
            BloodFXBootstrap.Trace(
                $"GibPartial: death #{message.DeathId} ({message.Kind}{(message.Replay ? ", replay" : "")}, {woundLimbs}) on ragdoll "
                + $"'{body.gameObject.name}': {hidden} limb(s) hidden, {pieces} piece(s), {spurts} spurt(s).");
        }

        private static void OpenShare(uint deathId, ref bool open)
        {
            if (open)
                return;

            BloodFXDirector.OpenGibDecalShare(deathId);
            open = true;
        }

        /// <summary>
        /// Switches off the chain under <paramref name="anchor"/> (the bones
        /// <see cref="ChainBones"/> holds, anchor first) and remembers it for <see cref="Reapply"/>.
        /// </summary>
        private static void Hide(TornBody torn, DeadBodyInfo body, Transform anchor)
        {
            var rigidbodies = new List<Rigidbody>(ChainBones.Count);
            var colliders = new List<Collider>(ChainBones.Count);
            for (int i = 0; i < ChainBones.Count; i++)
            {
                Transform bone = torn.Transforms[ChainBones[i]];
                if (bone == null)
                    continue;

                if (bone.TryGetComponent(out Rigidbody rigidbody))
                    rigidbodies.Add(rigidbody);

                bone.GetComponents(ColliderScratch);
                for (int c = 0; c < ColliderScratch.Count; c++)
                {
                    // The corpse's scan node is the body's, whatever bone carries it.
                    if (ColliderScratch[c].GetComponent<ScanNodeProperties>() == null)
                        colliders.Add(ColliderScratch[c]);
                }

                bone.GetComponents(JointScratch);
                for (int j = 0; j < JointScratch.Count; j++)
                    UnityEngine.Object.Destroy(JointScratch[j]);
            }

            ColliderScratch.Clear();
            JointScratch.Clear();

            // A joint elsewhere on the corpse that holds a torn body would drag the hidden limb.
            Joint[] joints = body.GetComponentsInChildren<Joint>(true);
            for (int i = 0; i < joints.Length; i++)
            {
                Joint joint = joints[i];
                if (joint == null || joint.transform.IsChildOf(anchor) || joint.connectedBody == null)
                    continue;

                if (rigidbodies.Contains(joint.connectedBody))
                    UnityEngine.Object.Destroy(joint);
            }

            anchor.localScale = Vector3.zero;
            var chain = new TornChain(rigidbodies.ToArray(), colliders.ToArray());
            torn.Chains.Add(chain);
            Hold(chain);
        }

        private static void Hold(TornChain chain)
        {
            for (int i = 0; i < chain.Rigidbodies.Length; i++)
            {
                Rigidbody rigidbody = chain.Rigidbodies[i];
                if (rigidbody == null)
                    continue;

                rigidbody.isKinematic = true;
                rigidbody.detectCollisions = false;
            }

            for (int i = 0; i < chain.Colliders.Length; i++)
            {
                Collider collider = chain.Colliders[i];
                if (collider != null)
                    collider.enabled = false;
            }
        }

        // ------------------------------------------------------------------ rig

        /// <summary>The corpse's record, flattening its rig the first time it is torn or split.</summary>
        private static TornBody Track(DeadBodyInfo body)
        {
            int id = body.GetInstanceID();
            for (int i = Torn.Count - 1; i >= 0; i--)
            {
                TornBody known = Torn[i];
                if (known.Body == null)
                {
                    Torn.RemoveAt(i);
                    continue;
                }

                if (known.InstanceId == id)
                    return known;
            }

            Transform[] transforms = body.GetComponentsInChildren<Transform>(true);
            var indexOf = new Dictionary<Transform, int>(transforms.Length);
            for (int i = 0; i < transforms.Length; i++)
                indexOf[transforms[i]] = i;

            var bodyPartOf = new Dictionary<Transform, int>();
            Rigidbody[] parts = body.bodyParts;
            if (parts != null)
            {
                for (int i = 0; i < parts.Length; i++)
                {
                    if (parts[i] != null && !bodyPartOf.ContainsKey(parts[i].transform))
                        bodyPartOf.Add(parts[i].transform, i);
                }
            }

            var bones = new BloodFXGibRigBone[transforms.Length];
            for (int i = 0; i < transforms.Length; i++)
            {
                Transform transform = transforms[i];
                Transform parent = transform.parent;
                int parentIndex = parent != null && indexOf.TryGetValue(parent, out int p) ? p : -1;
                int bodyPart = bodyPartOf.TryGetValue(transform, out int b) ? b : -1;
                bones[i] = new BloodFXGibRigBone(transform.name, parentIndex, bodyPart);
            }

            var tracked = new TornBody(body, id, transforms, bones);
            Torn.Add(tracked);
            return tracked;
        }

        private static Transform FindBone(TornBody torn, string name)
        {
            if (name == null)
                return null;

            for (int i = 0; i < torn.Bones.Length; i++)
            {
                if (string.Equals(torn.Bones[i].Name, name, System.StringComparison.Ordinal))
                    return torn.Transforms[i];
            }

            return null;
        }

        // The slot Track tagged for bodyParts[5]; -1 only when the body has no bodyParts[5].
        private static int PinBodyPartIndex(DeadBodyInfo body)
        {
            Rigidbody[] parts = body.bodyParts;
            if (parts == null || parts.Length <= PinBodyPart)
                return -1;

            return BodyPartIndexOf(body, parts[PinBodyPart]);
        }

        private static int BodyPartIndexOf(DeadBodyInfo body, Rigidbody part)
        {
            Rigidbody[] parts = body.bodyParts;
            if (part == null || parts == null)
                return -1;

            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == part)
                    return i;
            }

            return -1;
        }

        private static Vector3 BodyPartVelocity(DeadBodyInfo body, int index, Vector3 fallback)
        {
            Rigidbody[] parts = body.bodyParts;
            if (parts == null || index < 0 || index >= parts.Length || parts[index] == null)
                return fallback;

            return parts[index].velocity;
        }

        private static Vector3 NearestBodyVelocity(Transform bone, Vector3 fallback)
        {
            Rigidbody rigidbody = bone.GetComponentInParent<Rigidbody>();
            return rigidbody != null ? rigidbody.velocity : fallback;
        }

        /// <summary>The way the limb pointed: towards its first child, else away from its parent.</summary>
        private static Vector3 Outward(Transform anchor, Vector3 fallback)
        {
            Vector3 direction = anchor.childCount > 0 ? anchor.GetChild(0).position - anchor.position : Vector3.zero;
            if (direction.sqrMagnitude < 0.000001f && anchor.parent != null)
                direction = anchor.position - anchor.parent.position;

            return direction.sqrMagnitude < 0.000001f ? fallback : direction.normalized;
        }

        // ------------------------------------------------------------------ seeds

        private static uint LimbSeed(uint seed, BloodFXGibPartialLimb limb)
        {
            return BloodFXGibRoll.Mix(seed ^ unchecked((uint)limb * LimbSalt));
        }

        /// <summary>Each axis in [-scale, scale], drawn from <paramref name="seed"/>.</summary>
        private static Vector3 SeededVector(uint seed, float scale)
        {
            return new Vector3(Unit(seed, 0x68E31DA4u), Unit(seed, 0xB5297A4Du), Unit(seed, 0x1B56C4E9u)) * scale;
        }

        private static float Unit(uint seed, uint salt)
        {
            return (BloodFXGibRoll.Mix(seed ^ salt) >> 8) * (2f / 16777216f) - 1f;
        }

        private static Vector3 ToVector(in BloodFXGibVec3 value)
        {
            return new Vector3(value.X, value.Y, value.Z);
        }

        // ------------------------------------------------------------------ records

        private sealed class TornBody
        {
            internal readonly DeadBodyInfo Body;
            internal readonly int InstanceId;
            internal readonly Transform[] Transforms;
            internal readonly BloodFXGibRigBone[] Bones;
            internal readonly List<TornChain> Chains = new List<TornChain>(2);

            // The limbs hidden on this corpse, so a limb never tears twice (#1571).
            internal BloodFXGibPartialLimb TornLimbs;

            internal TornBody(DeadBodyInfo body, int instanceId, Transform[] transforms, BloodFXGibRigBone[] bones)
            {
                Body = body;
                InstanceId = instanceId;
                Transforms = transforms;
                Bones = bones;
            }
        }

        private sealed class TornChain
        {
            internal readonly Rigidbody[] Rigidbodies;
            internal readonly Collider[] Colliders;

            internal TornChain(Rigidbody[] rigidbodies, Collider[] colliders)
            {
                Rigidbodies = rigidbodies;
                Colliders = colliders;
            }
        }
    }
}
