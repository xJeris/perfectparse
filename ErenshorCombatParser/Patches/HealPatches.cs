using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ErenshorCombatParser.Core;
using ErenshorCombatParser.Models;

namespace ErenshorCombatParser.Patches
{
    /// <summary>
    /// Harmony patches for healing methods on Stats.
    /// Uses manual patching for reliability (same as DamagePatches).
    /// </summary>
    public static class HealPatches
    {
        // Cached reflection accessor for SpellVessel.resonating (private field)
        private static FieldInfo _resonatingField;

        // Bard song healer context. UseSkill.CommitBardSong resolves all of a
        // song's healing synchronously (target heal, group heal, lifetap) via
        // Stats.HealMe(int), which HealMe_Simple_Postfix otherwise assumes is
        // always a self-heal. CommitBardSong_Prefix/Postfix bracket the call
        // so the postfix can attribute source correctly for other-targeted
        // song heals instead of crediting the recipient as their own healer.
        private static Character _songCaster;
        private static string _songName;

        public static void Apply(Harmony harmony)
        {
            var self = typeof(HealPatches);
            var statsType = typeof(Stats);

            // ============================================================
            // Stats.HealMe(Spell, int, bool, bool, Character) — full spell heal
            // ============================================================
            try
            {
                var healFull = statsType.GetMethod("HealMe", BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(Spell), typeof(int), typeof(bool), typeof(bool), typeof(Character) },
                    null);
                if (healFull != null)
                {
                    harmony.Patch(healFull,
                        postfix: new HarmonyMethod(self.GetMethod(nameof(HealMe_Full_Postfix),
                            BindingFlags.Static | BindingFlags.NonPublic)));
                }
                else
                {
                    Log.Warning("Stats.HealMe(Spell,int,bool,bool,Character) NOT FOUND");
                }
            }
            catch (Exception ex) { Log.Error("HealMe(full) patch failed: " + ex); }

            // ============================================================
            // Stats.HealMe(int) — simple heal
            // ============================================================
            try
            {
                var healSimple = statsType.GetMethod("HealMe", BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(int) },
                    null);
                if (healSimple != null)
                {
                    harmony.Patch(healSimple,
                        prefix: new HarmonyMethod(self.GetMethod(nameof(HealMe_Simple_Prefix),
                            BindingFlags.Static | BindingFlags.NonPublic)),
                        postfix: new HarmonyMethod(self.GetMethod(nameof(HealMe_Simple_Postfix),
                            BindingFlags.Static | BindingFlags.NonPublic)));
                }
                else
                {
                    Log.Warning("Stats.HealMe(int) NOT FOUND");
                }
            }
            catch (Exception ex) { Log.Error("HealMe(int) patch failed: " + ex); }

            // ============================================================
            // Stats.TickEffects — HoT tracking (private method)
            // ============================================================
            try
            {
                var tickEffects = statsType.GetMethod("TickEffects",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (tickEffects != null)
                {
                    harmony.Patch(tickEffects,
                        prefix: new HarmonyMethod(self.GetMethod(nameof(TickEffects_Prefix),
                            BindingFlags.Static | BindingFlags.NonPublic)),
                        postfix: new HarmonyMethod(self.GetMethod(nameof(TickEffects_Postfix),
                            BindingFlags.Static | BindingFlags.NonPublic)));
                }
                else
                {
                    Log.Warning("Stats.TickEffects NOT FOUND");
                }
            }
            catch (Exception ex) { Log.Error("TickEffects patch failed: " + ex); }

            // ============================================================
            // SpellVessel.ResolveSpell — resonance context tracking
            // ============================================================
            try
            {
                var svType = typeof(SpellVessel);
                _resonatingField = svType.GetField("resonating",
                    BindingFlags.NonPublic | BindingFlags.Instance);

                if (_resonatingField != null)
                {
                    var resolveSpell = svType.GetMethod("ResolveSpell",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    if (resolveSpell != null)
                    {
                        harmony.Patch(resolveSpell,
                            prefix: new HarmonyMethod(self.GetMethod(nameof(ResolveSpell_Prefix),
                                BindingFlags.Static | BindingFlags.NonPublic)),
                            postfix: new HarmonyMethod(self.GetMethod(nameof(ResolveSpell_Postfix),
                                BindingFlags.Static | BindingFlags.NonPublic)));
                    }
                    else
                    {
                        Log.Warning("SpellVessel.ResolveSpell NOT FOUND — resonance tracking disabled");
                    }
                }
                else
                {
                    Log.Warning("SpellVessel.resonating field NOT FOUND — resonance tracking disabled");
                }
            }
            catch (Exception ex) { Log.Warning("ResolveSpell resonance patch failed: " + ex.Message); }

            // ============================================================
            // UseSkill.CommitBardSong — bard song healer context
            // ============================================================
            try
            {
                var commitBardSong = typeof(UseSkill).GetMethod("CommitBardSong",
                    BindingFlags.Public | BindingFlags.Instance);
                if (commitBardSong != null)
                {
                    harmony.Patch(commitBardSong,
                        prefix: new HarmonyMethod(self.GetMethod(nameof(CommitBardSong_Prefix),
                            BindingFlags.Static | BindingFlags.NonPublic)),
                        postfix: new HarmonyMethod(self.GetMethod(nameof(CommitBardSong_Postfix),
                            BindingFlags.Static | BindingFlags.NonPublic)));
                }
                else
                {
                    Log.Warning("UseSkill.CommitBardSong NOT FOUND — song healing will misattribute as self-heal");
                }
            }
            catch (Exception ex) { Log.Warning("CommitBardSong patch failed: " + ex.Message); }
        }

        // ============================================================
        // SpellVessel.ResolveSpell — resonance context
        // ============================================================

        static void ResolveSpell_Prefix(SpellVessel __instance)
        {
            try
            {
                if (_resonatingField != null)
                    ResonanceContext.IsResonance = (bool)_resonatingField.GetValue(__instance);
            }
            catch (Exception) { }
        }

        static void ResolveSpell_Postfix()
        {
            ResonanceContext.IsResonance = false;
        }

        // ============================================================
        // Postfix implementations
        // ============================================================

        static void HealMe_Full_Postfix(
            int __result,
            Stats __instance,
            Spell _spell,
            int _amt,
            bool _isCrit,
            bool _isMana,
            Character _source)
        {
            try
            {
                // Skip 0-amount heals — these are HoT-only spells (e.g. Group Regrowth)
                // where the direct heal is 0 and actual healing comes via TickEffects.
                if (__result <= 0 && !_isMana) return;

                CombatEventBus.EmitHeal(new HealEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Type = _isMana ? "ManaRestore" : "Heal",
                    SourceId = EntityRegistry.ResolveId(_source),
                    TargetId = __instance.Myself != null
                        ? EntityRegistry.ResolveId(__instance.Myself)
                        : null,
                    SpellName = _spell != null ? _spell.SpellName : null,
                    RawAmount = _amt,
                    ActualAmount = __result,
                    Critical = _isCrit,
                    IsMana = _isMana,
                    IsResonance = ResonanceContext.IsResonance
                }, _source, __instance.Myself);
            }
            catch (Exception ex) { Log.Error("HealMe_Full error: " + ex); }
        }

        // ============================================================
        // Stats.HealMe(int) — simple heal prefix/postfix
        // ============================================================
        public struct SimpleHealState
        {
            public int PreHP;
            public string SpellName;
        }

        static void HealMe_Simple_Prefix(Stats __instance, ref SimpleHealState __state)
        {
            try
            {
                __state.PreHP = __instance.CurrentHP;

                // Capture CombatContext now — it holds the spell/skill name from
                // the prefix that fired earlier in the same frame (e.g. ResolveSpell
                // sets "Spell:Lifetap Bolt", DoSkill sets "Skill:Drain Life").
                // Reading in the prefix ensures we get it before anything clears it.
                string ctx = __instance.Myself != null
                    ? CombatContext.Get(__instance.Myself)
                    : null;

                if (ctx != null)
                {
                    // Strip the "Spell:" or "Skill:" prefix to show the actual name
                    int colon = ctx.IndexOf(':');
                    __state.SpellName = colon >= 0 ? ctx.Substring(colon + 1) : ctx;
                }
            }
            catch (Exception ex) { Log.Warning("HealMe_Simple_Prefix: " + ex.Message); }
        }

        static void HealMe_Simple_Postfix(Stats __instance, int _amt, SimpleHealState __state)
        {
            try
            {
                int actualHealed = __instance.CurrentHP - __state.PreHP;
                if (actualHealed <= 0) return; // no healing occurred

                Character target = __instance.Myself;
                string targetId = target != null ? EntityRegistry.ResolveId(target) : null;

                // Inside UseSkill.CommitBardSong, HealMe(int) heals the song's
                // target/group members, not the caster — attribute to the
                // singer instead of assuming a self-heal.
                Character source = _songCaster != null && !ReferenceEquals(_songCaster, target)
                    ? _songCaster
                    : target;
                string sourceId = ReferenceEquals(source, target)
                    ? targetId
                    : EntityRegistry.ResolveId(source);
                string spellName;
                if (_songCaster != null)
                {
                    spellName = "Song:" + (_songName ?? "Unknown");
                    // Credit only the chords/notes that actually contribute healing
                    // on this specific call (target heal vs. group heal vs. lifetap
                    // use different chord subsets — see SongContext).
                    string chords = SongContext.ConsumeHeal();
                    if (!string.IsNullOrEmpty(chords))
                        spellName += "|" + chords;
                }
                else
                {
                    spellName = __state.SpellName ?? "Self Heal";
                }

                CombatEventBus.EmitHeal(new HealEvent
                {
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Type = "HealSimple",
                    SourceId = sourceId,
                    TargetId = targetId,
                    SpellName = spellName,
                    RawAmount = _amt,
                    ActualAmount = actualHealed,
                    Critical = false,
                    IsMana = false
                }, source, target);
            }
            catch (Exception ex) { Log.Error("HealMe_Simple error: " + ex); }
        }

        // ============================================================
        // UseSkill.CommitBardSong — brackets song healing so
        // HealMe_Simple_Postfix can attribute other-targeted heals
        // (target heal, group heal, lifetap) to the singer.
        // ============================================================
        static void CommitBardSong_Prefix(UseSkill __instance, BardSong _song)
        {
            try
            {
                if (_song == null || _song.songID == null) return;
                var ch = __instance.GetComponent<Character>();
                if (ch == null) return;
                _songCaster = ch;
                _songName = _song.songID.SkillName ?? "Song";
            }
            catch (Exception) { }
        }

        static void CommitBardSong_Postfix()
        {
            _songCaster = null;
            _songName = null;
        }

        // ============================================================
        // Stats.TickEffects — per-slot HoT tracking
        // ============================================================

        public struct HoTInfo
        {
            public string SpellName;
            public Character Owner; // deferred — only resolved if healing occurs
            public int ExpectedAmount;
        }

        public struct TickEffectsState
        {
            public int PreHP;
            public List<HoTInfo> ActiveHoTs;
        }

        static void TickEffects_Prefix(Stats __instance, ref TickEffectsState __state)
        {
            try
            {
                __state.PreHP = __instance.CurrentHP;

                // Scan all 30 status effect slots for active HoTs, mirroring the
                // game's TickEffects condition (Stats.cs line 1540):
                //   TargetHealing > 0 && Duration > 0 && DamageType == Physical
                //   && (CombatStance == null || !CombatStance.StopRegen)
                bool regenBlocked = __instance.CombatStance != null
                    && __instance.CombatStance.StopRegen;

                List<HoTInfo> hots = null;

                if (!regenBlocked)
                {
                    for (int i = 0; i < 30; i++)
                    {
                        var slot = __instance.StatusEffects[i];
                        if (slot == null || slot.Effect == null) continue;

                        var effect = slot.Effect;
                        if (effect.TargetHealing <= 0) continue;
                        if (slot.Duration <= 0f) continue;
                        if (effect.MyDamageType != GameData.DamageType.Physical) continue;

                        // Check for destroyed Unity objects before accessing properties
                        var owner = slot.Owner;
                        bool ownerAlive = !ReferenceEquals(owner, null) && owner;

                        // Replicate the game's tick amount calculation (Stats.cs lines 1542-1549)
                        // WornEffect (equipment passive regen) heals at flat value — no scaling
                        int expected = effect.TargetHealing;
                        if (!effect.WornEffect && ownerAlive && owner.MyStats != null)
                        {
                            expected += UnityEngine.Mathf.RoundToInt(
                                (float)owner.MyStats.WisScaleMod / 100f
                                * (float)owner.MyStats.GetCurrentWis() * 10f);
                            if (owner.MyStats.CharacterClass == GameData.ClassDB.Druid)
                            {
                                expected += owner.MyStats.GetCurrentWis();
                            }
                        }

                        if (hots == null) hots = new List<HoTInfo>();
                        hots.Add(new HoTInfo
                        {
                            SpellName = effect.SpellName,
                            Owner = ownerAlive ? owner : null,
                            ExpectedAmount = expected
                        });
                    }
                }

                __state.ActiveHoTs = hots;
            }
            catch (Exception ex) { Log.Warning("HealTickEffects_Prefix: " + ex.Message); }
        }

        static void TickEffects_Postfix(Stats __instance, TickEffectsState __state)
        {
            try
            {
                int delta = __instance.CurrentHP - __state.PreHP;
                if (delta <= 0) return;

                string targetId = __instance.Myself != null
                    ? EntityRegistry.ResolveId(__instance.Myself)
                    : null;

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                var hots = __state.ActiveHoTs;
                if (hots == null || hots.Count == 0)
                {
                    // Fallback: no HoT slots found but HP increased — generic event
                    CombatEventBus.EmitHeal(new HealEvent
                    {
                        Timestamp = now,
                        Type = "HoT",
                        SourceId = targetId,
                        TargetId = targetId,
                        SpellName = "HoT:Unknown",
                        RawAmount = delta,
                        ActualAmount = delta,
                        Critical = false,
                        IsMana = false
                    }, __instance.Myself, __instance.Myself);
                    return;
                }

                // Distribute actual delta proportionally across active HoTs
                // based on their expected tick amounts
                int totalExpected = 0;
                for (int i = 0; i < hots.Count; i++)
                    totalExpected += hots[i].ExpectedAmount;

                if (totalExpected <= 0) totalExpected = 1;

                int distributed = 0;
                for (int i = 0; i < hots.Count; i++)
                {
                    var hot = hots[i];
                    int actual;
                    if (i == hots.Count - 1)
                    {
                        // Last HoT gets the remainder to avoid rounding drift
                        actual = delta - distributed;
                    }
                    else
                    {
                        actual = (int)((long)delta * hot.ExpectedAmount / totalExpected);
                    }

                    if (actual <= 0) continue;
                    distributed += actual;

                    // Resolve entity ID only now — avoids registering entities
                    // for HoTs that never actually healed anything
                    string sourceId = hot.Owner != null
                        ? EntityRegistry.ResolveId(hot.Owner)
                        : null;

                    CombatEventBus.EmitHeal(new HealEvent
                    {
                        Timestamp = now,
                        Type = "HoT",
                        SourceId = sourceId ?? targetId,
                        TargetId = targetId,
                        SpellName = "HoT:" + (hot.SpellName ?? "Unknown"),
                        RawAmount = hot.ExpectedAmount,
                        ActualAmount = actual,
                        Critical = false,
                        IsMana = false
                    }, hot.Owner ?? __instance.Myself, __instance.Myself);
                }
            }
            catch (Exception ex) { Log.Error("TickEffects error: " + ex); }
        }
    }
}
