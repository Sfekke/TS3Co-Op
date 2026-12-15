using Sims3.Gameplay;
using Sims3.Gameplay.ActorSystems;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.CAS;
using Sims3.Gameplay.Skills;
using Sims3.Gameplay.Socializing;
using Sims3.UI;
using System;
using System.Collections.Generic;
using System.Text;

namespace TS3CoOp
{
    // Live world sync (round 11): the owner of a household streams its state, everyone else applies it to their puppets.
    //   S|hh|F|funds                          household funds
    //   S|hh|M|sim|kind:val,...               motives (every 5 s)
    //   S|hh|B|sim|part|parts|guid:origin:min,...   moodlets, the full set (split over lines; applied when all parts are in)
    //   S|hh|K|sim|guid:level:points,...      skills (each line on its own)
    //   S|hh|L|simA|simB|liking|ltr           relationship, one sender per pair
    //   H|hh|f|k|b|l                          fingerprints, every 30 s; two misses in a row -> R|hh|areas to the owner
    // Owner authority: the server only forwards S/H from the household's owner, R only to the owner.
    // Ids and guids in hex. Values are applied quietly (fields, not events) where the game would fire side effects.
    public partial class Instantiator
    {
        private const bool kStateSyncPopups = false;   // true: show a popup when applying a line fails (debugging)
        private const int kStateMaxLine = 180;         // "C|" + this fits the mailbox's 200 characters

        private static Dictionary<string, string> sStateLast = new Dictionary<string, string>();     // what we last sent, by key
        private static Dictionary<string, string> sStateOut = new Dictionary<string, string>();      // waiting to go, newest wins
        private static List<string> sStateOutOrder = new List<string>();
        private static Dictionary<ulong, List<string>> sBuffParts = new Dictionary<ulong, List<string>>();
        private static Dictionary<ulong, int> sBuffPartCount = new Dictionary<ulong, int>();
        private static Dictionary<ulong, int> sFingerMisses = new Dictionary<ulong, int>();
        private static Dictionary<ulong, DateTime> sRepairAskedAt = new Dictionary<ulong, DateTime>();
        private static Dictionary<ulong, bool> sPlayerHouseholds = new Dictionary<ulong, bool>();
        private static string sPlayerHouseholdsFrom = null;
        private static int sStateApplyFailures = 0;

        private static readonly CommodityKind[] kSyncedMotives = new CommodityKind[] {
            CommodityKind.Hunger, CommodityKind.Energy, CommodityKind.Bladder, CommodityKind.Hygiene,
            CommodityKind.Social, CommodityKind.Fun, CommodityKind.VampireThirst };

        // Moodlets with side effects (story, transformations, life states) never sync. Only plain BuffInstance ones do.
        private static readonly string[] kSkipBuffWords = new string[] {
            "Pregnan", "Labor", "Ghost", "Zombie", "Vampire", "Werewolf", "Mummy", "Transform", "Fairy", "Witch", "Genie",
            "Simbot", "Plant", "Alien", "Death", "Dying", "Imaginary", "Mermaid", "Haunt", "Curse", "Abduct", "Teleport" };

        private static void ResetStateSync()
        {
            sStateLast.Clear(); sStateOut.Clear(); sStateOutOrder.Clear();
            sBuffParts.Clear(); sBuffPartCount.Clear(); sFingerMisses.Clear(); sRepairAskedAt.Clear();
            sPlayerHouseholdsFrom = null;
            ResetObjectSync();
        }

        // ---------- owner side ----------

        private static void StateSyncPump()
        {
            if (sHold) return;
            Household mine = MyOwnedHousehold();
            if (mine != null && sPumpCount % 5 == 0) { try { WatchBuyMode(mine); } catch (Exception ex) { SyncLogError("buy watch", ex); StateApplyFailed(ex); } }   // also in build/buy
            if (!GameStates.IsLiveState) return;
            if (mine != null)
            {
                try
                {
                    if (sPumpCount % 10 == 0) { CollectFunds(mine); CollectBuffs(mine); CollectSkills(mine); CollectInventories(mine); }
                    if (sPumpCount % 50 == 25) { CollectMotives(mine); CollectRelationships(mine); }
                    if (sPumpCount % 300 == 150)
                        Mailbox.QueueAction("C|H|" + mine.HouseholdId.ToString("X") + "|" + Fingerprint(mine, "f") + "|" + Fingerprint(mine, "k")
                            + "|" + Fingerprint(mine, "b") + "|" + Fingerprint(mine, "l"));
                }
                catch (Exception ex) { SyncLogError("collect", ex); if (kStateSyncPopups) ShowError(ex); }
            }
            // One line per pump, and only while the outbox is nearly empty: interactions go first.
            if (sStateOutOrder.Count > 0 && Mailbox.PendingCount < 3)
            {
                string key = sStateOutOrder[0];
                sStateOutOrder.RemoveAt(0);
                string line;
                if (sStateOut.TryGetValue(key, out line))
                {
                    sStateOut.Remove(key);
                    if (line.Length + 2 > Mailbox.MaxActionText) SyncLog("OUT dropped, too long (" + line.Length + "): " + line.Substring(0, 40));
                    else if (line.IndexOf("|O|") > 0 || line.IndexOf("|I|") > 0) SyncLog("OUT " + line.Substring(0, Math.Min(60, line.Length)));
                    Mailbox.QueueAction("C|" + line);
                }
            }
        }

        // Our household, if the server lists us as its player (PLAYERS).
        private static Household MyOwnedHousehold()
        {
            Household h = Household.ActiveHousehold;
            if (h == null) return null;
            return IsPlayerHousehold(h.HouseholdId) ? h : null;
        }

        private static bool IsPlayerHousehold(ulong id)
        {
            string text = sPlayersText;
            if (text == null) return false;
            if (text != sPlayerHouseholdsFrom)
            {
                sPlayerHouseholdsFrom = text;
                sPlayerHouseholds.Clear();
                foreach (string entry in text.Split(','))
                {
                    int eq = entry.LastIndexOf('=');
                    ulong hh;
                    if (eq > 0 && ulong.TryParse(entry.Substring(eq + 1), out hh)) sPlayerHouseholds[hh] = true;
                }
            }
            return sPlayerHouseholds.ContainsKey(id);
        }

        private static void Enqueue(string key, string line)
        {
            if (!sStateOut.ContainsKey(key)) sStateOutOrder.Add(key);
            sStateOut[key] = line;
        }

        // Changed since last time? Then remember it.
        private static bool Changed(string key, string value)
        {
            string last;
            if (sStateLast.TryGetValue(key, out last) && last == value) return false;
            sStateLast[key] = value;
            return true;
        }

        // A list split over lines of at most kStateMaxLine. Every part goes again when anything changed.
        private static void EnqueueParts(string area, string head, string keyBase, List<string> entries, bool numbered)
        {
            List<string> parts = new List<string>();
            StringBuilder sb = new StringBuilder();
            foreach (string e in entries)
            {
                if (sb.Length > 0 && head.Length + sb.Length + e.Length + 12 > kStateMaxLine) { parts.Add(sb.ToString()); sb.Length = 0; }
                if (sb.Length > 0) sb.Append(',');
                sb.Append(e);
            }
            parts.Add(sb.ToString());   // an empty set is one empty part
            // Old parts still waiting are out of date now.
            for (int i = sStateOutOrder.Count - 1; i >= 0; i--)
                if (sStateOutOrder[i].StartsWith(keyBase + "|")) { sStateOut.Remove(sStateOutOrder[i]); sStateOutOrder.RemoveAt(i); }
            for (int i = 0; i < parts.Count; i++)
                Enqueue(keyBase + "|" + i, head + (numbered ? i + "|" + parts.Count + "|" : "") + parts[i]);
        }

        private static string Head(Household h, string area)
        {
            return "S|" + h.HouseholdId.ToString("X") + "|" + area + "|";
        }

        private static void CollectFunds(Household h)
        {
            string v = h.FamilyFunds.ToString();
            if (Changed("F", v)) Enqueue("F", Head(h, "F") + v);
        }

        private static void CollectMotives(Household h)
        {
            foreach (SimDescription sd in h.AllSimDescriptions)
            {
                Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                if (sim == null || sim.Motives == null) continue;
                StringBuilder sb = new StringBuilder();
                foreach (CommodityKind k in kSyncedMotives)
                {
                    Motive m = sim.Motives.GetMotive(k);
                    if (m == null) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(((int)k).ToString("X")).Append(':').Append(((int)Math.Round(m.Value)).ToString());
                }
                string key = "M|" + sd.SimDescriptionId.ToString("X");
                if (Changed(key, sb.ToString())) Enqueue(key, Head(h, "M") + sd.SimDescriptionId.ToString("X") + "|" + sb);
            }
        }

        private static bool SyncableBuff(BuffInstance b)
        {
            if (b == null || b.GetType() != typeof(BuffInstance) || b.PermaMoodlet) return false;
            string name = b.Guid.ToString();
            foreach (string w in kSkipBuffWords) if (name.IndexOf(w) >= 0) return false;
            return true;
        }

        private static List<BuffInstance> SyncableBuffs(Sims3.Gameplay.Actors.Sim sim)
        {
            List<BuffInstance> list = new List<BuffInstance>();
            if (sim == null || sim.BuffManager == null) return list;
            foreach (BuffInstance b in sim.BuffManager.List) if (SyncableBuff(b)) list.Add(b);
            list.Sort(delegate(BuffInstance x, BuffInstance y) { return ((ulong)x.Guid).CompareTo((ulong)y.Guid); });
            return list;
        }

        private static void CollectBuffs(Household h)
        {
            foreach (SimDescription sd in h.AllSimDescriptions)
            {
                Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                if (sim == null || sim.BuffManager == null) continue;
                List<string> entries = new List<string>();
                StringBuilder ids = new StringBuilder();
                foreach (BuffInstance b in SyncableBuffs(sim))
                {
                    entries.Add(((ulong)b.Guid).ToString("X") + ":" + ((ulong)b.BuffOrigin).ToString("X") + ":" + ((int)b.TimeoutCount).ToString());
                    ids.Append(((ulong)b.Guid).ToString("X")).Append(',');
                }
                // Only the set counts as a change (the minutes tick down all the time); they ride along when the set changes.
                string key = "B|" + sd.SimDescriptionId.ToString("X");
                if (Changed(key, ids.ToString())) EnqueueParts("B", Head(h, "B") + sd.SimDescriptionId.ToString("X") + "|", key, entries, true);
            }
        }

        private static List<string> SkillEntries(SimDescription sd, bool withPoints)
        {
            List<string> entries = new List<string>();
            if (sd.SkillManager == null) return entries;
            List<Skill> skills = new List<Skill>(sd.SkillManager.List);
            skills.Sort(delegate(Skill x, Skill y) { return ((ulong)x.Guid).CompareTo((ulong)y.Guid); });
            foreach (Skill s in skills)
            {
                if (s == null || (s.SkillLevel <= 0 && s.SkillPoints <= 0f)) continue;
                entries.Add(((ulong)s.Guid).ToString("X") + ":" + s.SkillLevel + (withPoints ? ":" + (int)s.SkillPoints : ""));
            }
            return entries;
        }

        private static void CollectSkills(Household h)
        {
            foreach (SimDescription sd in h.AllSimDescriptions)
            {
                List<string> entries = SkillEntries(sd, true);
                string key = "K|" + sd.SimDescriptionId.ToString("X");
                if (Changed(key, string.Join(",", entries.ToArray()))) EnqueueParts("K", Head(h, "K") + sd.SimDescriptionId.ToString("X") + "|", key, entries, false);
            }
        }

        // One sender per pair: when the other Sim belongs to a player too (us included), the lower SimDescriptionId sends.
        private static bool SendsPair(SimDescription a, SimDescription b)
        {
            if (b == null) return false;
            bool bPlayed = b.Household != null && IsPlayerHousehold(b.Household.HouseholdId);
            return !bPlayed || a.SimDescriptionId < b.SimDescriptionId;
        }

        private static void CollectRelationships(Household h)
        {
            foreach (SimDescription a in h.AllSimDescriptions)
            {
                Relationship[] rels = Relationship.GetRelationships(a);
                if (rels == null) continue;
                foreach (Relationship r in rels)
                {
                    if (r == null || r.LTR == null) continue;
                    SimDescription b = r.GetOtherSimDescription(a);
                    if (!SendsPair(a, b)) continue;
                    string v = ((int)Math.Round(r.LTR.Liking)) + "|" + LtrState(r.LTR);
                    string key = "L|" + a.SimDescriptionId.ToString("X") + "|" + b.SimDescriptionId.ToString("X");
                    if (Changed(key, v)) Enqueue(key, Head(h, "L") + a.SimDescriptionId.ToString("X") + "|" + b.SimDescriptionId.ToString("X") + "|" + v);
                }
            }
        }

        // ---------- fingerprints ----------

        // FNV-1a over a canonical text of one area. Same code on both sides, so equal state = equal hash.
        // k: skill levels only (points move between updates), b: the moodlet set, l: only pairs between players' Sims
        // (a townie may exist on one PC only), liking in steps of 10.
        private static string Fingerprint(Household h, string area)
        {
            StringBuilder sb = new StringBuilder();
            if (area == "f") sb.Append(h.FamilyFunds);
            List<SimDescription> sims = new List<SimDescription>(h.AllSimDescriptions);
            sims.Sort(delegate(SimDescription x, SimDescription y) { return x.SimDescriptionId.CompareTo(y.SimDescriptionId); });
            foreach (SimDescription sd in sims)
            {
                if (area == "k") sb.Append(sd.SimDescriptionId).Append('=').Append(string.Join(",", SkillEntries(sd, false).ToArray())).Append(';');
                else if (area == "b")
                {
                    sb.Append(sd.SimDescriptionId).Append('=');
                    foreach (BuffInstance b in SyncableBuffs(sd.CreatedSim)) sb.Append(((ulong)b.Guid).ToString("X")).Append(',');
                    sb.Append(';');
                }
                else if (area == "l")
                {
                    Relationship[] rels = Relationship.GetRelationships(sd);
                    if (rels == null) continue;
                    List<string> pairs = new List<string>();
                    foreach (Relationship r in rels)
                    {
                        if (r == null || r.LTR == null) continue;
                        SimDescription o = r.GetOtherSimDescription(sd);
                        if (o == null || o.Household == null || !IsPlayerHousehold(o.Household.HouseholdId) || !SendsPair(sd, o)) continue;
                        pairs.Add(o.SimDescriptionId + ":" + (int)Math.Round(r.LTR.Liking / 10f) + ":" + LtrState(r.LTR));
                    }
                    pairs.Sort(string.CompareOrdinal);
                    sb.Append(sd.SimDescriptionId).Append('=').Append(string.Join(",", pairs.ToArray())).Append(';');
                }
            }
            uint hash = 2166136261u;
            string text = sb.ToString();
            for (int i = 0; i < text.Length; i++) { hash ^= text[i]; hash *= 16777619u; }
            return hash.ToString("X8");
        }

        // H|hh|f|k|b|l from the owner. Two misses in a row (one can be a line still on its way) -> ask for those areas.
        private static void OnFingerprint(string rest)
        {
            try
            {
                string[] p = rest.Split('|');
                ulong hhId;
                if (p.Length < 5 || !TryHex(p[0], out hhId) || !GameStates.IsLiveState) return;
                Household h = FindHousehold(hhId);
                if (h == null || h == Household.ActiveHousehold) return;
                string areas = "";
                string[] names = new string[] { "f", "k", "b", "l" };
                for (int i = 0; i < 4; i++) if (Fingerprint(h, names[i]) != p[i + 1]) areas += names[i];
                if (areas.Length == 0) { sFingerMisses[hhId] = 0; return; }
                int misses;
                sFingerMisses.TryGetValue(hhId, out misses);
                sFingerMisses[hhId] = ++misses;
                if (misses < 2) return;
                DateTime last;
                if (sRepairAskedAt.TryGetValue(hhId, out last) && DateTime.Now < last.AddSeconds(60)) return;
                sRepairAskedAt[hhId] = DateTime.Now;
                sFingerMisses[hhId] = 0;
                Mailbox.QueueAction("C|R|" + rest.Substring(0, rest.IndexOf('|')) + "|" + areas);
                Notify("Re-syncing " + HouseholdLabel(h) + " (" + AreaNames(areas) + ")");
            }
            catch (Exception ex) { StateApplyFailed(ex); }
        }

        private static string AreaNames(string areas)
        {
            List<string> n = new List<string>();
            if (areas.IndexOf('f') >= 0) n.Add("funds");
            if (areas.IndexOf('k') >= 0) n.Add("skills");
            if (areas.IndexOf('b') >= 0) n.Add("moodlets");
            if (areas.IndexOf('l') >= 0) n.Add("relationships");
            return string.Join(", ", n.ToArray());
        }

        // R|hh|areas: someone's copy of our household is off. Forget what we sent there, so it all goes again (motives too).
        private static void OnRepairRequest(string rest)
        {
            string[] p = rest.Split('|');
            ulong hhId;
            Household mine = MyOwnedHousehold();
            if (p.Length < 2 || !TryHex(p[0], out hhId) || mine == null || mine.HouseholdId != hhId) return;
            string areas = p[1].ToUpper() + "M";   // keys start with F, M, B, K or L
            List<string> drop = new List<string>();
            foreach (string key in sStateLast.Keys)
                if (areas.IndexOf(key[0]) >= 0) drop.Add(key);
            foreach (string key in drop) sStateLast.Remove(key);
        }

        // ---------- receiving side ----------

        private static void OnStateLine(string rest)
        {
            try
            {
                if (!GameStates.IsLiveState) return;   // a load or Edit Town: the fingerprint repairs what we miss
                string[] p = rest.Split('|');
                ulong hhId;
                if (p.Length < 3 || !TryHex(p[0], out hhId)) return;
                Household h = FindHousehold(hhId);
                bool objOrInv = p.Length > 1 && (p[1] == "O" || p[1] == "I");
                if (h == null) { if (objOrInv) SyncLog("S recv " + p[1] + ": household " + p[0] + " unknown here"); return; }
                if (h == Household.ActiveHousehold)
                {
                    // Never someone else's word on our own Sims. Logged, because a shared or misassigned household lands here.
                    if (objOrInv) SyncLog("S recv " + p[1] + " ignored: household " + p[0] + " is our own active household");
                    return;
                }
                string area = p[1];
                if (area == "F") { int funds; if (int.TryParse(p[2], out funds) && funds != h.FamilyFunds) h.SetFamilyFunds(funds, false); return; }
                if (area == "O") { ApplyObjectLine(p); return; }   // buy mode objects (ObjectSync)
                if (p.Length < 4) return;
                ulong simId;
                if (!TryHex(p[2], out simId)) return;
                SimDescription sd = null;
                foreach (SimDescription d in h.AllSimDescriptions) if (d.SimDescriptionId == simId) { sd = d; break; }
                if (sd == null) return;
                if (area == "M") ApplyMotives(sd, p[3]);
                else if (area == "K") ApplySkills(sd, p[3]);
                else if (area == "B" && p.Length >= 6) CollectBuffPart(sd, p[3], p[4], p[5]);
                else if (area == "L" && p.Length >= 6) ApplyRelationship(sd, p[3], p[4], p[5]);
                else if (area == "I" && p.Length >= 6) CollectInventoryPart(sd, p[3], p[4], p[5]);
            }
            catch (Exception ex) { SyncLogError("apply " + rest.Substring(0, Math.Min(30, rest.Length)), ex); StateApplyFailed(ex); }
        }

        private static System.Reflection.FieldInfo sMotiveValue, sMotiveUI, sLtrLiking, sLtrState;

        private static System.Reflection.FieldInfo FindField(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                System.Reflection.FieldInfo f = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        // Straight into the motive's fields (mValue, mUIValue): Motive.Value's setter skips insatiable motives and
        // Motives.SetValue fires events. Same trick as Sims3Online's MotiveStateMirror.
        private static void ApplyMotives(SimDescription sd, string list)
        {
            Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
            if (sim == null || sim.Motives == null) return;
            if (sMotiveValue == null) { sMotiveValue = FindField(typeof(Motive), "mValue"); sMotiveUI = FindField(typeof(Motive), "mUIValue"); }
            foreach (string e in list.Split(','))
            {
                string[] kv = e.Split(':');
                ulong kind; int v;
                if (kv.Length < 2 || !TryHex(kv[0], out kind) || !int.TryParse(kv[1], out v)) continue;
                Motive m = sim.Motives.GetMotive((CommodityKind)(int)kind);
                if (m == null) continue;
                float f = Math.Max(-100f, Math.Min(100f, (float)v));
                if (sMotiveValue != null) sMotiveValue.SetValue(m, f); else m.Value = f;
                if (sMotiveUI != null) sMotiveUI.SetValue(m, f);
            }
        }

        // Only up: lowering a skill has no safe call. Points only when the level matches.
        private static void ApplySkills(SimDescription sd, string list)
        {
            if (sd.SkillManager == null || list.Length == 0) return;
            foreach (string e in list.Split(','))
            {
                string[] kv = e.Split(':');
                ulong guid; int level, points;
                if (kv.Length < 3 || !TryHex(kv[0], out guid) || !int.TryParse(kv[1], out level) || !int.TryParse(kv[2], out points)) continue;
                Skill s = sd.SkillManager.GetElement((SkillNames)guid);
                if (s == null) s = sd.SkillManager.AddElement((SkillNames)guid);
                if (s == null) continue;
                if (s.SkillLevel < level) s.ForceSkillLevelUp(level);
                if (s.SkillLevel == level) s.SkillPoints = points;
            }
        }

        private static void CollectBuffPart(SimDescription sd, string partText, string countText, string list)
        {
            int part, count;
            if (!int.TryParse(partText, out part) || !int.TryParse(countText, out count) || count < 1 || part < 0 || part >= count) return;
            ulong id = sd.SimDescriptionId;
            List<string> parts;
            int known;
            if (!sBuffParts.TryGetValue(id, out parts) || !sBuffPartCount.TryGetValue(id, out known) || known != count || part == 0)
            {
                parts = new List<string>();
                for (int i = 0; i < count; i++) parts.Add(null);
                sBuffParts[id] = parts;
                sBuffPartCount[id] = count;
            }
            parts[part] = list;
            foreach (string s in parts) if (s == null) return;
            sBuffParts.Remove(id);
            ApplyBuffs(sd, string.Join(",", parts.ToArray()));
        }

        // The owner's moodlet set: remove the syncable ones it doesn't have, add the missing ones, take its minutes left.
        private static void ApplyBuffs(SimDescription sd, string list)
        {
            Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
            if (sim == null || sim.BuffManager == null) return;
            Dictionary<ulong, string[]> target = new Dictionary<ulong, string[]>();
            foreach (string e in list.Split(','))
            {
                string[] kv = e.Split(':');
                ulong guid;
                if (kv.Length >= 3 && TryHex(kv[0], out guid)) target[guid] = kv;
            }
            foreach (BuffInstance b in SyncableBuffs(sim))
                if (!target.ContainsKey((ulong)b.Guid)) sim.BuffManager.RemoveElement(b.Guid);
            foreach (KeyValuePair<ulong, string[]> t in target)
            {
                BuffNames name = (BuffNames)t.Key;
                ulong origin; int minutes;
                TryHex(t.Value[1], out origin);
                if (!sim.BuffManager.HasElement(name)) sim.BuffManager.AddElement(name, (Origin)origin);
                BuffInstance added = sim.BuffManager.GetElement(name);
                if (added != null && int.TryParse(t.Value[2], out minutes) && minutes > 0 && minutes < 100000) added.TimeoutCount = minutes;
            }
        }

        // Quietly, like Sims3Online: the LTR's own fields, so no romance/wedding events fire twice.
        private static void ApplyRelationship(SimDescription a, string otherText, string likingText, string stateText)
        {
            ulong otherId; int liking, state;
            if (!TryHex(otherText, out otherId) || !int.TryParse(likingText, out liking) || !int.TryParse(stateText, out state)) return;
            SimDescription b = SimDescription.Find(otherId);
            if (b == null) return;   // a Sim that only exists on the owner's PC
            Relationship r = Relationship.Get(a, b, true);
            if (r == null || r.LTR == null) return;
            if (sLtrLiking == null) { sLtrLiking = FindField(typeof(LongTermRelationship), "mLiking"); sLtrState = FindField(typeof(LongTermRelationship), "mCurrentLtr"); }
            if (sLtrLiking != null) sLtrLiking.SetValue(r.LTR, Math.Max(-100f, Math.Min(100f, (float)liking)));
            if (sLtrState != null) sLtrState.SetValue(r.LTR, Enum.ToObject(sLtrState.FieldType, state));
        }

        private static int LtrState(LongTermRelationship ltr)
        {
            if (sLtrState == null) { sLtrLiking = FindField(typeof(LongTermRelationship), "mLiking"); sLtrState = FindField(typeof(LongTermRelationship), "mCurrentLtr"); }
            return sLtrState != null ? Convert.ToInt32(sLtrState.GetValue(ltr)) : 0;
        }

        private static Household FindHousehold(ulong id)
        {
            foreach (Household h in Household.sHouseholdList) if (h != null && h.HouseholdId == id) return h;
            return null;
        }

        private static bool TryHex(string s, out ulong v)
        {
            return ulong.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out v);
        }

        private static void StateApplyFailed(Exception ex)
        {
            sStateApplyFailures++;
            if (kStateSyncPopups) ShowError(ex);
        }
    }
}
