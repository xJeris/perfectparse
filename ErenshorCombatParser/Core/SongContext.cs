namespace ErenshorCombatParser.Core
{
    /// <summary>
    /// Per-song-cast chord attribution. UseSkill.CommitBardSong pre-sums each
    /// chord's contribution into a handful of totals (baseTargDmg, baseAEDmg,
    /// baseTargHeal, baseGroupHealing) before making the actual MagicDamageMe/
    /// HealMe calls, so the call site itself has no idea which chords fed that
    /// number. ContextPatches.CommitBardSong_Prefix replicates the game's own
    /// per-chord categorization (mirroring BardSong.ProcessSong) and stashes
    /// one chord-name list per category here. DamagePatches/HealPatches read
    /// the right list based on call order, since CommitBardSong always makes
    /// calls in this fixed sequence:
    ///
    ///   MagicDamageMe (target dmg, 0-1x) -> HealMe (target heal, 0-1x)
    ///   -> loop nearby enemies: MagicDamageMe (AE dmg, Nx, same chord list)
    ///   -> HealMe (lifetap, 0-1x, not chord-attributable)
    ///   -> loop group/raid: HealMe (group heal, Nx, same chord list)
    ///
    /// The first MagicDamageMe call in a song cast is always the target hit;
    /// every subsequent one is AE. HealMe calls are trickier: the first one
    /// is always the target heal, but the lifetap self-heal (when the song's
    /// baseLifetap > 0) always lands between the target heal and the group
    /// heal loop, and it isn't chord-attributable. It can't be told apart
    /// from the group loop's first hit by identity alone — the singer's own
    /// Stats is appended to the group/raid friend list too (always last),
    /// so a self-targeted HealMe could legitimately be either. The only
    /// reliable signal is call order: lifetap, when it fires, is always
    /// exactly the 2nd HealMe(int) call. ContextPatches.CommitBardSong_Prefix
    /// reads _song.baseLifetap (set by external modifiers before ProcessSong
    /// runs, never touched by chords) and passes whether to expect it via
    /// BeginSong's hasLifetap.
    /// </summary>
    public static class SongContext
    {
        public static bool Active;

        private static string _targDmgChords;
        private static string _aeDmgChords;
        private static string _targHealChords;
        private static string _groupHealChords;
        private static bool _hasLifetap;

        private static bool _targDmgConsumed;
        private static int _healCallCount;

        public static void BeginSong(string targDmgChords, string aeDmgChords, string targHealChords, string groupHealChords, bool hasLifetap)
        {
            Active = true;
            _targDmgChords = targDmgChords;
            _aeDmgChords = aeDmgChords;
            _targHealChords = targHealChords;
            _groupHealChords = groupHealChords;
            _hasLifetap = hasLifetap;
            _targDmgConsumed = false;
            _healCallCount = 0;
        }

        public static void EndSong()
        {
            Active = false;
            _targDmgChords = null;
            _aeDmgChords = null;
            _targHealChords = null;
            _groupHealChords = null;
        }

        /// <summary>
        /// Call once per MagicDamageMe hit while a song cast is active.
        /// Returns the chord list attributable to that hit, or null.
        /// </summary>
        public static string ConsumeMagicDamage()
        {
            if (!Active) return null;
            if (!_targDmgConsumed)
            {
                _targDmgConsumed = true;
                return _targDmgChords;
            }
            return _aeDmgChords;
        }

        /// <summary>
        /// Call once per HealMe(int) hit while a song cast is active.
        /// Returns the chord list attributable to that hit, or null for the
        /// lifetap self-heal (2nd call, only when the song has lifetap),
        /// which isn't chord-specific.
        /// </summary>
        public static string ConsumeHeal()
        {
            if (!Active) return null;
            _healCallCount++;
            if (_healCallCount == 1) return _targHealChords;
            if (_healCallCount == 2 && _hasLifetap) return null;
            return _groupHealChords;
        }

        public static void Reset()
        {
            Active = false;
            _targDmgChords = null;
            _aeDmgChords = null;
            _targHealChords = null;
            _groupHealChords = null;
            _hasLifetap = false;
            _targDmgConsumed = false;
            _healCallCount = 0;
        }
    }
}
