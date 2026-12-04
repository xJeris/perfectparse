using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ErenshorCombatParser.Core;

namespace ErenshorCombatParser.Patches
{
    /// <summary>
    /// Prefix patches that set CombatContext before damage methods fire.
    /// This lets DamagePatches know whether damage came from melee, bow,
    /// a skill, a spell, or a wand bolt. Context is keyed by attacker
    /// Character to prevent cross-entity contamination in the same frame.
    /// </summary>
    [HarmonyPatch]
    public static class ContextPatches
    {
        /// <summary>
        /// Returns true if the skill applies a bleed effect through any path:
        /// direct EffectToApply, CastOnTarget that IS a bleed, or CastOnTarget
        /// with a StatusEffectToApply that is a bleed.
        /// </summary>
        private static bool SkillAppliesBleed(Skill skill)
        {
            if (skill.EffectToApply != null && skill.EffectToApply.BleedDamagePercent > 0)
                return true;
            var cast = skill.CastOnTarget;
            if (cast != null)
            {
                if (cast.BleedDamagePercent > 0)
                    return true;
                if (cast.StatusEffectToApply != null && cast.StatusEffectToApply.BleedDamagePercent > 0)
                    return true;
            }
            return false;
        }

        // ============================================================
        // Player melee attacks
        // ============================================================
        [HarmonyPatch(typeof(PlayerCombat), "HandleDamageResult")]
        [HarmonyPrefix]
        static void PlayerMelee_Prefix(PlayerCombat __instance)
        {
            try
            {
                var ch = __instance.GetComponent<Character>();
                if (ch != null)
                    CombatContext.Set(ch, "Melee");
            }
            catch (Exception) { }
        }

        // ============================================================
        // NPC/Sim melee attacks (private methods)
        // ============================================================
        [HarmonyPatch(typeof(NPC), "PerformMeleeHit")]
        [HarmonyPrefix]
        static void NPCMelee_Prefix(NPC __instance)
        {
            try
            {
                var ch = __instance.GetComponent<Character>();
                if (ch != null)
                    CombatContext.Set(ch, "Melee");
            }
            catch (Exception) { }
        }

        [HarmonyPatch(typeof(NPC), "PerformMeleeHitPreCalc")]
        [HarmonyPrefix]
        static void NPCMeleePreCalc_Prefix(NPC __instance)
        {
            try
            {
                var ch = __instance.GetComponent<Character>();
                if (ch != null)
                    CombatContext.Set(ch, "Melee");
            }
            catch (Exception) { }
        }

        // ============================================================
        // Player/NPC skill usage
        // ============================================================
        /// <summary>
        /// Shared logic for DoSkill and DoSkillNoChecks prefixes.
        /// </summary>
        private static void HandleSkillPrefix(UseSkill instance, Skill skill)
        {
            if (skill == null) return;
            var ch = instance.GetComponent<Character>();
            if (ch == null) return;
            CombatContext.Set(ch, "Skill:" + (skill.SkillName ?? "Unknown"));
            // If this skill applies a bleed (directly or via CastOnTarget),
            // stash the skill name before ResolveSpell overwrites CombatContext
            if (SkillAppliesBleed(skill))
                DamagePatches.SetPendingBleedSkill(ch, skill.SkillName ?? "Unknown");
        }

        [HarmonyPatch(typeof(UseSkill), "DoSkill")]
        [HarmonyPrefix]
        static void DoSkill_Prefix(UseSkill __instance, Skill _skill)
        {
            try { HandleSkillPrefix(__instance, _skill); }
            catch (Exception) { }
        }

        [HarmonyPatch(typeof(UseSkill), "DoSkillNoChecks")]
        [HarmonyPrefix]
        static void DoSkillNoChecks_Prefix(UseSkill __instance, Skill _skill)
        {
            try { HandleSkillPrefix(__instance, _skill); }
            catch (Exception) { }
        }

        // ============================================================
        // Spell resolution (private method)
        // ============================================================
        [HarmonyPatch(typeof(SpellVessel), "ResolveSpell")]
        [HarmonyPrefix]
        static void ResolveSpell_Prefix(SpellVessel __instance)
        {
            try
            {
                if (__instance.spell != null)
                {
                    // SpellSource is a private CastSpell field; CastSpell.MyChar is the caster
                    var spellSource = Traverse.Create(__instance).Field("SpellSource").GetValue<CastSpell>();
                    var ch = spellSource?.MyChar;
                    if (ch != null)
                    {
                        var spell = __instance.spell;
                        // Spell.BardSong is the dev-confirmed flag for bard chords/
                        // notes, but it isn't consistently set on every bard spell
                        // asset in practice — also fall back to the Type used by
                        // BardSong.ProcessSong/Songbook to classify chords
                        // (SongDissonance) and notes (SongInspiration). They can be
                        // cast standalone (outside of CommitBardSong) via this same
                        // ResolveSpell path, so route them into the Song bucket by
                        // name instead of the generic Spell: bucket.
                        bool isBardSpell = spell.BardSong
                            || spell.Type == Spell.SpellType.SongDissonance
                            || spell.Type == Spell.SpellType.SongInspiration;
                        CombatContext.Set(ch, (isBardSpell ? "Song:" : "Spell:") + (spell.SpellName ?? "Unknown"));
                        // If this spell applies a bleed via StatusEffectToApply,
                        // stash the parent spell name for bleed attribution.
                        // Don't overwrite if DoSkill already set the skill name.
                        var se = spell.StatusEffectToApply;
                        if (se != null && se.BleedDamagePercent > 0
                            && !DamagePatches.HasPendingBleedSkill(ch))
                            DamagePatches.SetPendingBleedSkill(ch, spell.SpellName ?? "Unknown");
                    }
                }
            }
            catch (Exception) { }
        }

        // ============================================================
        // Spell-from-proc — captures bleed context before ResolveSpell
        // overwrites CombatContext. When a bleed spell is cast via proc
        // (weapon proc, skill proc, AddProc), CombatContext still holds
        // the Skill:/Melee context from the triggering attack.
        // ============================================================
        [HarmonyPatch(typeof(CastSpell), "StartSpellFromProc")]
        [HarmonyPrefix]
        static void StartSpellFromProc_Prefix(CastSpell __instance, Spell _spell)
        {
            try
            {
                if (_spell != null)
                {
                    bool isBleed = _spell.BleedDamagePercent > 0
                        || (_spell.StatusEffectToApply != null
                            && _spell.StatusEffectToApply.BleedDamagePercent > 0);
                    if (isBleed)
                    {
                        var ch = __instance.MyChar;
                        if (ch != null)
                        {
                            // If DoSkill already set a pending bleed skill name
                            // (e.g. "Arterial Razor"), don't overwrite it with the
                            // generic CombatContext (which may be "Bow" by now).
                            // Only set from CombatContext if there's no pending entry.
                            if (!DamagePatches.HasPendingBleedSkill(ch))
                            {
                                string ctx = CombatContext.Get(ch);
                                if (ctx != null)
                                    DamagePatches.SetPendingBleedSkill(ch, ctx);
                            }
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        // ============================================================
        // Bard song resolution (public method)
        // CommitBardSong performs all song damage/heal/buff resolution in
        // one synchronous call, but is never reached through DoSkill/
        // ResolveSpell in the same frame — it fires from a delayed strum
        // coroutine (LockInBardSong), a UI callback (CommitFromUI), or a
        // periodic Hum pulse (UseSkill.Update). CombatContext would be
        // stale or unset by the time it runs, so we set it fresh here,
        // immediately before the damage/heal calls inside the method body.
        // ============================================================
        [HarmonyPatch(typeof(UseSkill), "CommitBardSong")]
        [HarmonyPrefix]
        static void CommitBardSong_Prefix(UseSkill __instance, BardSong _song)
        {
            try
            {
                if (_song == null || _song.songID == null) return;
                var ch = __instance.GetComponent<Character>();
                if (ch == null) return;
                string songName = _song.songID.SkillName ?? "Unknown";
                CombatContext.Set(ch, "Song:" + songName);

                // DoT chords (e.g. "Unsetting Sustain") apply via AddStatusEffect
                // inside this same method call and tick later through TickEffects.
                // Bracket the call with the song's display name so DamagePatches'
                // AddStatusEffect postfix can record which song each chord's
                // application came from — a chord cast standalone (outside a song)
                // leaves this unset and keeps its own name.
                DamagePatches.SetPendingSongName(ch, songName);

                // Replicate BardSong.ProcessSong's per-chord categorization so
                // damage/heal events can credit only the chords that actually fed
                // that specific number — a chord slotted for a buff/charm that
                // contributes nothing to damage or healing on this cast should
                // never show up on a damage/heal line. ProcessSong itself runs
                // later in the method body (after totals are consumed by the
                // DamageMe/HealMe calls we're attributing), so we build our own
                // independent chord-name lists here from _song.Chords directly.
                string targDmg = null, aeDmg = null, targHeal = null, groupHeal = null;
                if (_song.Chords != null && _song.Chords.Count > 0)
                {
                    List<string> targDmgList = null, aeDmgList = null, targHealList = null, groupHealList = null;
                    foreach (var chord in _song.Chords)
                    {
                        if (chord == null || string.IsNullOrEmpty(chord.SpellName)) continue;

                        if (chord.TargetDamage > 0 && chord.SpellDurationInTicks <= 1)
                        {
                            if (chord.GroupEffect)
                                (aeDmgList ?? (aeDmgList = new List<string>())).Add(chord.SpellName);
                            else
                                (targDmgList ?? (targDmgList = new List<string>())).Add(chord.SpellName);
                        }
                        if (chord.HP > 0)
                        {
                            if (chord.GroupEffect)
                                (groupHealList ?? (groupHealList = new List<string>())).Add(chord.SpellName);
                            else
                                (targHealList ?? (targHealList = new List<string>())).Add(chord.SpellName);
                        }
                    }
                    if (targDmgList != null) targDmg = string.Join(", ", targDmgList);
                    if (aeDmgList != null) aeDmg = string.Join(", ", aeDmgList);
                    if (targHealList != null) targHeal = string.Join(", ", targHealList);
                    if (groupHealList != null) groupHeal = string.Join(", ", groupHealList);
                }
                SongContext.BeginSong(targDmg, aeDmg, targHeal, groupHeal, _song.baseLifetap > 0f);
            }
            catch (Exception) { }
        }

        [HarmonyPatch(typeof(UseSkill), "CommitBardSong")]
        [HarmonyPostfix]
        static void CommitBardSong_Postfix(UseSkill __instance)
        {
            SongContext.EndSong();
            var ch = __instance.GetComponent<Character>();
            DamagePatches.ClearPendingSongName(ch);
        }

        // ============================================================
        // Wand bolt delivery (private method)
        // ============================================================
        [HarmonyPatch(typeof(WandBolt), "DeliverDamage")]
        [HarmonyPrefix]
        static void DeliverDamage_Prefix(WandBolt __instance)
        {
            try
            {
                var ch = __instance.SourceChar;
                if (ch != null)
                {
                    if (__instance.DmgType == GameData.DamageType.Physical)
                        CombatContext.Set(ch, "Bow");
                    else
                        CombatContext.Set(ch, "Wand");
                }
            }
            catch (Exception) { }
        }

        // ============================================================
        // NPC Bow attacks — 5 overloads
        // Using TargetMethods to patch all at once
        // ============================================================
        [HarmonyPatch]
        static class NPCBowPatches
        {
            [HarmonyTargetMethods]
            static IEnumerable<MethodBase> TargetMethods()
            {
                var npcType = typeof(NPC);
                foreach (var method in npcType.GetMethods(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (method.Name == "DoBowAttack")
                        yield return method;
                }
            }

            [HarmonyPrefix]
            static void Prefix(NPC __instance)
            {
                try
                {
                    var ch = __instance.GetComponent<Character>();
                    if (ch != null)
                        CombatContext.Set(ch, "Bow");
                }
                catch (Exception) { }
            }
        }

        // ============================================================
        // Crit detection — Stats.isCriticalAttack() postfix
        // The game's DoSkill/DoSkillNoChecks call isCriticalAttack()
        // but never pass the result through DamageMe's _criticalHit
        // parameter. We capture it here so DamageMe_Postfix can
        // correct the flag.
        // ============================================================
        [HarmonyPatch(typeof(Stats), "isCriticalAttack")]
        [HarmonyPostfix]
        static void IsCriticalAttack_Postfix(bool __result, Stats __instance)
        {
            try
            {
                if (__result && __instance.Myself != null)
                    CombatContext.SetCrit(__instance.Myself);
            }
            catch (Exception) { }
        }
    }
}
