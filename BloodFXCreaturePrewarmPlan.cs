namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>One thing the creature blood prewarm (#1439 W10-1) shows for one frame off-screen.</summary>
    internal enum BloodFXCreaturePrewarmItem
    {
        /// <summary>A new wound set's gush with its drip, a child of the gush: one activation each, never apart.</summary>
        WoundGush,

        /// <summary>The same wound set's floor splash.</summary>
        WoundSplash,

        /// <summary>One slot of the slash pool (<see cref="BloodFXCreaturePrewarmStep.Slot"/>).</summary>
        Slash,

        /// <summary>One creature body mark projector, destroyed after its frame.</summary>
        BodyMark,
    }

    /// <summary>One planned activation step and the frame of the run it belongs to.</summary>
    internal readonly struct BloodFXCreaturePrewarmStep
    {
        internal readonly BloodFXCreaturePrewarmItem Item;

        /// <summary>The slash slot; 0 for every other item.</summary>
        internal readonly int Slot;

        /// <summary>Graphs or projectors this step turns on; counted against the frame budget.</summary>
        internal readonly int Activations;

        /// <summary>The frame of the run, from 0: the first frame after the request runs frame 0.</summary>
        internal readonly int Frame;

        internal BloodFXCreaturePrewarmStep(BloodFXCreaturePrewarmItem item, int slot, int activations, int frame)
        {
            Item = item;
            Slot = slot;
            Activations = activations;
            Frame = frame;
        }
    }

    /// <summary>
    /// What the creature blood prewarm (#1439 W10-1) can show on this machine and what is already
    /// warm. The prefab flags mean the bundle is open, available and has that graph or projector.
    /// </summary>
    internal readonly struct BloodFXCreaturePrewarmInputs
    {
        /// <summary>The master <c>Blood Effects Enabled</c> switch.</summary>
        internal readonly bool BloodEnabled;

        /// <summary>Wounds and slashes can show: the master switch and <c>Creature Streams Enabled</c>.</summary>
        internal readonly bool WoundsEnabled;

        /// <summary>The body mark cap after <c>BloodFXCreatureMarkRule.Cap</c>; 0 turns body marks off.</summary>
        internal readonly int BodyMarkCap;

        internal readonly bool Gush;
        internal readonly bool Drip;
        internal readonly bool Splash;
        internal readonly bool Slash;
        internal readonly bool Body;

        /// <summary>Slots in the slash pool.</summary>
        internal readonly int SlashSlots;

        /// <summary>A wound set is pooled, open or finishing: its graphs were made and played.</summary>
        internal readonly bool WoundSetWarm;

        /// <summary>Bit <c>i</c> set: slash slot <c>i</c> was already made.</summary>
        internal readonly int WarmSlashSlots;

        /// <summary>A body mark was warmed earlier this session.</summary>
        internal readonly bool BodyWarm;

        internal BloodFXCreaturePrewarmInputs(
            bool bloodEnabled,
            bool woundsEnabled,
            int bodyMarkCap,
            bool gush,
            bool drip,
            bool splash,
            bool slash,
            bool body,
            int slashSlots,
            bool woundSetWarm,
            int warmSlashSlots,
            bool bodyWarm)
        {
            BloodEnabled = bloodEnabled;
            WoundsEnabled = woundsEnabled;
            BodyMarkCap = bodyMarkCap;
            Gush = gush;
            Drip = drip;
            Splash = splash;
            Slash = slash;
            Body = body;
            SlashSlots = slashSlots;
            WoundSetWarm = woundSetWarm;
            WarmSlashSlots = warmSlashSlots;
            BodyWarm = bodyWarm;
        }
    }

    /// <summary>
    /// The creature blood prewarm's rules (#1439 W10-1, Y4NGZUpgrades#765). Plain BCL, so
    /// <c>tests/BloodFXGibRegression</c> proves the order, the frame budget and what is skipped.
    ///
    /// <para><b>What.</b> Everything the first creature cut uses for the first time, in this
    /// order: one wound set (the gush and its drip, then its splash), every slash slot, one body
    /// mark. A wound set already pooled, open or finishing, a slash slot already made and a body
    /// mark already warmed this session are left out, so a later round warms only what is missing
    /// and a fully warm machine plans nothing.</para>
    ///
    /// <para><b>Gates.</b> Blood off plans nothing and opens nothing. Wounds and slashes need
    /// <c>Creature Streams Enabled</c> (as <c>BeginCreatureWound</c> and <c>PlayCreatureSlash</c>
    /// do); the wound set needs a <c>gush</c> graph, and its drip and splash are optional parts.
    /// The body mark follows <c>PlaceCreatureBodyMark</c>'s own gates (a body prefab and a cap
    /// above 0), whatever the wounds switch says.</para>
    ///
    /// <para><b>Budget.</b> At most <see cref="MaxActivationsPerFrame"/> activations per frame. A
    /// step is never split: the gush and its drip are one step of two activations, so they always
    /// share one frame.</para>
    /// </summary>
    internal static class BloodFXCreaturePrewarmPlan
    {
        /// <summary>Most graphs or projectors the prewarm turns on in one frame.</summary>
        internal const int MaxActivationsPerFrame = 2;

        /// <summary>Steps besides the slash slots: the gush, the splash and the body mark.</summary>
        internal const int FixedSteps = 3;

        /// <summary>The most bits <see cref="BloodFXCreaturePrewarmInputs.WarmSlashSlots"/> holds.</summary>
        internal const int MaxSlashSlots = 31;

        /// <summary>The step array a plan over <paramref name="slashSlots"/> slash slots can fill.</summary>
        internal static int MaxSteps(int slashSlots)
        {
            return FixedSteps + ClampSlots(slashSlots);
        }

        /// <summary>Something can show here at all: blood on, and wounds on or a body mark cap above 0.</summary>
        internal static bool Wanted(bool bloodEnabled, bool woundsEnabled, int bodyMarkCap)
        {
            return bloodEnabled && (woundsEnabled || bodyMarkCap > 0);
        }

        /// <summary>
        /// The request has to open the bundle before it can plan: something can show here and the
        /// bundle was never opened. False when it is already open, or when nothing could show.
        /// </summary>
        internal static bool NeedsOpen(bool bloodEnabled, bool woundsEnabled, int bodyMarkCap, bool bundleLoaded)
        {
            return !bundleLoaded && Wanted(bloodEnabled, woundsEnabled, bodyMarkCap);
        }

        /// <summary>
        /// Write the ordered steps to <paramref name="steps"/>, each with its frame, and return how
        /// many there are. 0 means nothing is missing (or nothing can show). The array must hold
        /// <see cref="MaxSteps"/> of the input's slash slots.
        /// </summary>
        internal static int Build(in BloodFXCreaturePrewarmInputs inputs, BloodFXCreaturePrewarmStep[] steps)
        {
            int count = 0;
            int frame = 0;
            int used = 0;
            if (!inputs.BloodEnabled)
                return 0;

            if (inputs.WoundsEnabled)
            {
                if (inputs.Gush && !inputs.WoundSetWarm)
                {
                    Add(steps, ref count, ref frame, ref used, BloodFXCreaturePrewarmItem.WoundGush, 0, inputs.Drip ? 2 : 1);
                    if (inputs.Splash)
                        Add(steps, ref count, ref frame, ref used, BloodFXCreaturePrewarmItem.WoundSplash, 0, 1);
                }

                if (inputs.Slash)
                {
                    int slots = ClampSlots(inputs.SlashSlots);
                    for (int slot = 0; slot < slots; slot++)
                    {
                        if ((inputs.WarmSlashSlots & (1 << slot)) == 0)
                            Add(steps, ref count, ref frame, ref used, BloodFXCreaturePrewarmItem.Slash, slot, 1);
                    }
                }
            }

            if (inputs.BodyMarkCap > 0 && inputs.Body && !inputs.BodyWarm)
                Add(steps, ref count, ref frame, ref used, BloodFXCreaturePrewarmItem.BodyMark, 0, 1);

            return count;
        }

        /// <summary>Frames a plan of <paramref name="count"/> steps runs over: its last step's frame plus one.</summary>
        internal static int FrameCount(BloodFXCreaturePrewarmStep[] steps, int count)
        {
            return count > 0 ? steps[count - 1].Frame + 1 : 0;
        }

        /// <summary>
        /// The batching: a step joins the current frame while the frame stays within
        /// <see cref="MaxActivationsPerFrame"/>, else it opens the next frame. Never split; a step
        /// over the budget on its own gets a frame of its own.
        /// </summary>
        private static void Add(
            BloodFXCreaturePrewarmStep[] steps,
            ref int count,
            ref int frame,
            ref int used,
            BloodFXCreaturePrewarmItem item,
            int slot,
            int activations)
        {
            if (used > 0 && used + activations > MaxActivationsPerFrame)
            {
                frame++;
                used = 0;
            }

            steps[count] = new BloodFXCreaturePrewarmStep(item, slot, activations, frame);
            count++;
            used += activations;
        }

        private static int ClampSlots(int slashSlots)
        {
            return slashSlots < 0 ? 0 : (slashSlots > MaxSlashSlots ? MaxSlashSlots : slashSlots);
        }
    }
}
