using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.CAS;
using Sims3.SimIFace;
using Sims3.UI;
using System;
using System.Collections.Generic;
using System.Text;

namespace TS3CoOp
{
    // Round 12: inventories and buy mode objects, owner-authoritative, over the same S| lines as StateSync.
    //   S|hh|I|sim|part|parts|inst.type.group.count,...   a Sim's inventory (whole set, sent when it changes)
    //   S|hh|O|+|netId|inst.type.group|x;y;z|fx;fz|level  an object placed in buy mode on the owner's home lot
    //   S|hh|O|m|netId|x;y;z|fx;fz|level                  moved
    //   S|hh|O|-|netId                                    deleted or sold
    // Inventory items with their own data (books, food, ingredients, collectibles...) are left alone: a copy made from the
    // resource key alone would be an empty shell. Walls, floors, terrain and wall objects (doors, windows) stay on the save.
    public partial class Instantiator
    {
        private static readonly string[] kSkipInventoryWords = new string[] {
            "Book", "Ingredient", "Food", "Serving", "Plate", "Gem", "Metal", "Insect", "Fish", "Seed", "Rock", "Photo", "Painting",
            "Drawing", "Sculpture", "Present", "Gift", "Mail", "Letter", "Bill", "Recipe", "Collect", "Elixir", "Potion", "Ticket",
            "Coupon", "Voucher", "Card", "Bone", "Egg", "Plant", "Harvest", "Nectar", "Fossil", "Crystal", "Meteor", "Relic", "Urn" };
        private static readonly string[] kSkipBuyWords = new string[] {
            "Door", "Window", "Stair", "Ladder", "Fence", "Gate", "Column", "Railing", "Arch", "Pool", "Elevator", "Foundation",
            "Roof", "Wall", "Floor", "Terrain", "Spawner", "Mailbox", "Trashcan", "Lot", "Plumbbob", "Sim" };

        private static Dictionary<ulong, List<string>> sInvParts = new Dictionary<ulong, List<string>>();
        private static Dictionary<ulong, int> sInvPartCount = new Dictionary<ulong, int>();

        private sealed class Placed { public ResourceKey Key; public Vector3 Pos; public Vector3 Fwd; public int Level; }
        private static Dictionary<ulong, Placed> sBuySnapshot = null;   // our home lot when build/buy mode opened
        private static bool sWasBuildBuy = false;

        private static void ResetObjectSync()
        {
            sInvParts.Clear(); sInvPartCount.Clear(); sLotBaseline = null; sLotLastCheck = null; sLastModeText = null;
        }

        private static bool HasWord(string name, string[] words)
        {
            foreach (string w in words) if (name.IndexOf(w) >= 0) return true;
            return false;
        }

        private static string KeyText(ResourceKey k)
        {
            return k.InstanceId.ToString("X") + "." + k.TypeId.ToString("X") + "." + k.GroupId.ToString("X");
        }

        private static bool ParseKey(string[] p, int at, out ResourceKey key)
        {
            key = new ResourceKey(0, 0, 0);
            ulong inst, type, group;
            if (p.Length < at + 3 || !TryHex(p[at], out inst) || !TryHex(p[at + 1], out type) || !TryHex(p[at + 2], out group)) return false;
            key = new ResourceKey(inst, (uint)type, (uint)group);
            return true;
        }

        private static List<GameObject> InventoryItems(Sims3.Gameplay.Actors.Sim sim, bool checkInUse)
        {
            List<GameObject> list = new List<GameObject>();
            if (sim == null || sim.Inventory == null) return list;
            foreach (GameObject o in sim.Inventory.FindAll<GameObject>(checkInUse))
                if (o != null && !o.HasBeenDestroyed && !HasWord(o.GetType().Name, kSkipInventoryWords)) list.Add(o);
            return list;
        }

        // ---------- interactions on inventory items (the guitar case) ----------

        // The sender's Sim holds the target in its inventory or its hands: other PCs can't find it by NetId, so it goes as
        // "i" with the item's resource key and type name. Null when it's not such an item.
        private static string InventoryHint(Sims3.Gameplay.Interfaces.IGameObject target, Sims3.Gameplay.Actors.Sim actor)
        {
            GameObject obj = target as GameObject;
            if (obj == null || actor == null) return null;
            // In the inventory, or taken out of it and held (a guitar being played, Parent = the Sim), or flagged in inventory.
            bool mine = obj.Parent == actor || obj.InInventory || (actor.Inventory != null && actor.Inventory.Contains(obj));
            if (!mine && !sNetIdByObjectId.ContainsKey(obj.ObjectId.Value) && obj.ItemComp != null && !(obj is Sims3.Gameplay.Actors.Sim))
                mine = true;   // an item that can be carried, bought after the join: no NetId either way
            if (!mine) return null;
            return KeyText(obj.GetResourceKey()) + "." + obj.GetType().Name;
        }

        // The puppet's own copy: same resource key, else same type. It has none: we give it one (not for items with own data).
        private static Sims3.Gameplay.Interfaces.IGameObject FindInventoryTarget(Sims3.Gameplay.Actors.Sim actor, string hint)
        {
            string[] p = hint.Split('.');
            ResourceKey key;
            if (p.Length < 4 || !ParseKey(p, 0, out key) || actor.Inventory == null) return null;
            string typeName = p[3];
            GameObject sameType = null;
            foreach (GameObject o in actor.Inventory.FindAll<GameObject>(false))
            {
                if (o == null || o.HasBeenDestroyed) continue;
                if (o.GetResourceKey() == key) return o;
                if (sameType == null && o.GetType().Name == typeName) sameType = o;
            }
            if (sameType != null) return sameType;
            if (HasWord(typeName, kSkipInventoryWords)) return null;
            return AddToInventory(actor, key);
        }

        private static GameObject AddToInventory(Sims3.Gameplay.Actors.Sim sim, ResourceKey key)
        {
            GameObject obj = GlobalFunctions.CreateObjectOutOfWorld(key) as GameObject;
            if (obj == null) return null;
            if (HasWord(obj.GetType().Name, kSkipInventoryWords) || !sim.Inventory.TryToAdd(obj)) { obj.Destroy(); return null; }
            return obj;
        }

        // ---------- slice 4: inventories ----------

        private static void CollectInventories(Household h)
        {
            foreach (SimDescription sd in h.AllSimDescriptions)
            {
                Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                if (sim == null || sim.Inventory == null) continue;
                Dictionary<string, int> counts = new Dictionary<string, int>();
                foreach (GameObject o in InventoryItems(sim, false))
                {
                    string k = KeyText(o.GetResourceKey());
                    int n; counts.TryGetValue(k, out n); counts[k] = n + 1;
                }
                List<string> entries = new List<string>();
                foreach (KeyValuePair<string, int> c in counts) entries.Add(c.Key + "." + c.Value);
                entries.Sort(string.CompareOrdinal);
                string key = "I|" + sd.SimDescriptionId.ToString("X");
                if (Changed(key, string.Join(",", entries.ToArray())))
                {
                    SyncLog("INV send " + sd.FirstName + ": " + entries.Count + " kinds");
                    EnqueueParts("I", Head(h, "I") + sd.SimDescriptionId.ToString("X") + "|", key, entries, true);
                }
            }
        }

        private static void CollectInventoryPart(SimDescription sd, string partText, string countText, string list)
        {
            int part, count;
            if (!int.TryParse(partText, out part) || !int.TryParse(countText, out count) || count < 1 || part < 0 || part >= count) return;
            ulong id = sd.SimDescriptionId;
            List<string> parts;
            int known;
            if (!sInvParts.TryGetValue(id, out parts) || !sInvPartCount.TryGetValue(id, out known) || known != count || part == 0)
            {
                parts = new List<string>();
                for (int i = 0; i < count; i++) parts.Add(null);
                sInvParts[id] = parts;
                sInvPartCount[id] = count;
            }
            parts[part] = list;
            foreach (string s in parts) if (s == null) return;
            sInvParts.Remove(id);
            SyncLog("INV recv " + sd.FirstName + " (" + count + " parts)");
            ApplyInventory(sd, string.Join(",", parts.ToArray()));
        }

        // The owner's set: copies for what the puppet lacks, extra ones (not in use right now) go.
        private static void ApplyInventory(SimDescription sd, string list)
        {
            Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
            if (sim == null || sim.Inventory == null) { SyncLog("INV apply fail: puppet not in world"); return; }
            int made = 0, removed = 0, failed = 0;
            Dictionary<string, int> want = new Dictionary<string, int>();
            foreach (string e in list.Split(','))
            {
                int dot = e.LastIndexOf('.');
                int n;
                if (dot > 0 && int.TryParse(e.Substring(dot + 1), out n)) want[e.Substring(0, dot)] = n;
            }
            Dictionary<string, int> have = new Dictionary<string, int>();
            foreach (GameObject o in InventoryItems(sim, false))
            {
                string k = KeyText(o.GetResourceKey());
                int n; have.TryGetValue(k, out n); have[k] = n + 1;
            }
            foreach (GameObject o in InventoryItems(sim, true))   // free ones only: never pull an item out of the puppet's hands
            {
                string k = KeyText(o.GetResourceKey());
                int w; want.TryGetValue(k, out w);
                if (have[k] > w && sim.Inventory.TryToRemove(o)) { o.Destroy(); have[k] = have[k] - 1; removed++; }
            }
            foreach (KeyValuePair<string, int> w in want)
            {
                int n; have.TryGetValue(w.Key, out n);
                ResourceKey key;
                if (n >= w.Value || !ParseKey(w.Key.Split('.'), 0, out key)) continue;
                for (int i = n; i < Math.Min(w.Value, n + 10); i++) { if (AddToInventory(sim, key) == null) { failed++; break; } made++; }
            }
            SyncLog("INV apply ok: " + made + " added, " + removed + " removed" + (failed > 0 ? ", " + failed + " could not be made" : ""));
        }

        // ---------- slice 5: buy mode objects ----------

        // Owner, twice a second. Round 12c: don't rely on seeing the build/buy state at all. The lot is compared with how it
        // looked at the last check, but only in live mode and only once it has looked the same twice in a row (so objects still
        // appearing while a lot loads aren't taken for new ones). Whatever changed in build/buy shows up at the first settled
        // live check after it. Entering/leaving build/buy is still logged.
        private static Dictionary<ulong, Placed> sLotBaseline = null;
        private static Dictionary<ulong, Placed> sLotLastCheck = null;
        private static ulong sLotBaselineLot = 0;
        private static string sLastModeText = null;

        private static void WatchBuyMode(Household mine)
        {
            object sub = Sims3.Gameplay.GameStates.GetInWorldSubState();
            string mode = sub == null ? "none" : sub.GetType().Name;
            if (mode != sLastModeText) { SyncLog("OBJ mode " + (sLastModeText ?? "-") + " -> " + mode); sLastModeText = mode; }
            if (!GameStates.IsLiveState) return;
            Sims3.Gameplay.Core.Lot lot = SyncLot(mine);
            if (lot == null) return;
            Dictionary<ulong, Placed> now = SnapshotLot(mine, false);
            if (sLotBaseline == null || sLotBaselineLot != lot.LotId)
            {
                sLotBaseline = now; sLotLastCheck = now; sLotBaselineLot = lot.LotId;
                SyncLog("OBJ baseline " + now.Count + " objects on " + LotText(mine));
                return;
            }
            bool settled = sLotLastCheck != null && SameLot(sLotLastCheck, now);
            sLotLastCheck = now;
            if (!settled || SameLot(sLotBaseline, now)) return;
            SyncLog("OBJ lot changed since baseline: " + sLotBaseline.Count + " -> " + now.Count + " on " + LotText(mine));
            SendLotChanges(mine, sLotBaseline, now);
            sLotBaseline = now;
        }

        private static bool SameLot(Dictionary<ulong, Placed> a, Dictionary<ulong, Placed> b)
        {
            if (a.Count != b.Count) return false;
            foreach (KeyValuePair<ulong, Placed> x in a)
            {
                Placed y;
                if (!b.TryGetValue(x.Key, out y)) return false;
                if (Moved(x.Value.Pos, y.Pos) || Moved(x.Value.Fwd, y.Fwd) || x.Value.Level != y.Level) return false;
            }
            return true;
        }

        private static bool SyncableObject(GameObject o)
        {
            if (o == null || o.HasBeenDestroyed || !o.InWorld || o.InInventory) return false;
            if (o is Sims3.Gameplay.Actors.Sim || o is Sims3.Gameplay.Core.Lot || o.Parent is Sims3.Gameplay.Actors.Sim) return false;
            return !HasWord(o.GetType().Name, kSkipBuyWords);
        }

        private static string LotText(Household mine)
        {
            Sims3.Gameplay.Core.Lot lot = SyncLot(mine);
            return lot == null ? "no lot" : "lot " + lot.LotId + (mine != null && lot == mine.LotHome ? " (home)" : " (not home)");
        }

        // The lot we sync: the one our Sim is on (buy mode works on the current lot), else home.
        private static Sims3.Gameplay.Core.Lot SyncLot(Household mine)
        {
            Sims3.Gameplay.Actors.Sim sim = Sims3.Gameplay.Actors.Sim.ActiveActor;
            if (sim != null && sim.LotCurrent != null && sim.LotCurrent != Sims3.Gameplay.Core.LotManager.GetWorldLot()) return sim.LotCurrent;
            return mine != null ? mine.LotHome : null;
        }

        private static Dictionary<ulong, Placed> SnapshotLot(Household mine)
        {
            return SnapshotLot(mine, false);
        }

        private static Dictionary<ulong, Placed> SnapshotLot(Household mine, bool log)
        {
            Dictionary<ulong, Placed> snap = new Dictionary<ulong, Placed>();
            Sims3.Gameplay.Core.Lot lot = SyncLot(mine);
            if (lot == null) return snap;
            int skipped = 0;
            foreach (GameObject o in lot.GetObjects<GameObject>())
            {
                if (!SyncableObject(o)) { skipped++; continue; }
                Placed p = new Placed();
                p.Key = o.GetResourceKey(); p.Pos = o.Position; p.Fwd = o.ForwardVector; p.Level = o.Level;
                snap[o.ObjectId.Value] = p;
            }
            if (log) SyncLog("OBJ snapshot " + snap.Count + " kept, " + skipped + " skipped (Sims, doors, walls...)");
            return snap;
        }

        private static string Pos3(Vector3 v) { return PointText(v); }
        private static string Fwd2(Vector3 v)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            return v.x.ToString("0.###", inv) + ";" + v.z.ToString("0.###", inv);
        }

        private static void SendLotChanges(Household mine, Dictionary<ulong, Placed> before, Dictionary<ulong, Placed> after)
        {
            string head = Head(mine, "O");
            int added = 0, moved = 0, gone = 0;
            foreach (KeyValuePair<ulong, Placed> a in after)
            {
                Placed b;
                ulong netId;
                bool known = sNetIdByObjectId.TryGetValue(a.Key, out netId);
                if (!before.TryGetValue(a.Key, out b))
                {
                    // New: a NetId of its own, the same on every PC because we send it along.
                    netId = Fnv64("N|" + mine.HouseholdId + "|" + a.Key + "|" + DateTime.Now.Ticks);
                    RegisterNetId(netId, a.Key);
                    added++;
                    SyncLog("OBJ send + " + a.Value.Key.InstanceId.ToString("X") + " " + netId.ToString("X"));
                    Enqueue("O+|" + netId, head + "+|" + netId.ToString("X") + "|" + KeyText(a.Value.Key).Replace('.', '|') + "|"
                        + Pos3(a.Value.Pos) + "|" + Fwd2(a.Value.Fwd) + "|" + a.Value.Level);
                }
                else if (known && (Moved(a.Value.Pos, b.Pos) || Moved(a.Value.Fwd, b.Fwd) || a.Value.Level != b.Level))
                {
                    moved++;
                    Enqueue("Om|" + netId, head + "m|" + netId.ToString("X") + "|" + Pos3(a.Value.Pos) + "|" + Fwd2(a.Value.Fwd) + "|" + a.Value.Level);
                }
            }
            foreach (KeyValuePair<ulong, Placed> b in before)
            {
                ulong netId;
                if (after.ContainsKey(b.Key) || !sNetIdByObjectId.TryGetValue(b.Key, out netId)) continue;
                gone++;
                Enqueue("O-|" + netId, head + "-|" + netId.ToString("X"));
                sNetIdByObjectId.Remove(b.Key);
                sObjectsByNetId.Remove(netId);
            }
            SyncLog("OBJ changes: " + added + " placed, " + moved + " moved, " + gone + " gone, queued " + sStateOutOrder.Count);
        }

        private static bool Moved(Vector3 a, Vector3 b)
        {
            return Math.Abs(a.x - b.x) > 0.01f || Math.Abs(a.y - b.y) > 0.01f || Math.Abs(a.z - b.z) > 0.01f;
        }

        private static void RegisterNetId(ulong netId, ulong objectId)
        {
            sObjectsByNetId[netId] = new ObjectGuid(objectId);
            sNetIdByObjectId[objectId] = netId;
        }

        // Receiver: S|hh|O|op|netId|...  (p = the whole S line after "S|")
        private static void ApplyObjectLine(string[] p)
        {
            // p[0] hh, p[1] "O", p[2] op, p[3] netId
            ulong netId;
            if (p.Length < 4 || !TryHex(p[3], out netId)) { SyncLog("OBJ apply fail: bad line (" + p.Length + " parts)"); return; }
            string op = p[2];
            GameObject existing = FindObject(netId);
            SyncLog("OBJ recv " + op + " " + netId.ToString("X") + (existing != null ? " (known here)" : ""));
            if (op == "-")
            {
                if (existing == null) { SyncLog("OBJ apply fail -: object " + netId.ToString("X") + " not known here"); return; }
                sNetIdByObjectId.Remove(existing.ObjectId.Value);
                sObjectsByNetId.Remove(netId);
                existing.Destroy();
                SyncLog("OBJ apply ok -");
                return;
            }
            Vector3 pos, fwd;
            int level;
            int at = op == "+" ? 7 : 4;
            // Object positions may be anywhere, 0,0,0 included: not ParsePoint, which rejects that as "no point".
            if (p.Length < at + 3 || !ParsePos3(p[at], out pos) || !ParseFwd(p[at + 1], out fwd) || !int.TryParse(p[at + 2], out level))
            { SyncLog("OBJ apply fail " + op + ": bad position/level"); return; }
            if (op == "m")
            {
                if (existing == null) { SyncLog("OBJ apply fail m: object not known here"); return; }
                existing.SetPosition(pos);
                existing.SetForward(fwd);
                SyncLog("OBJ apply ok m " + existing.GetType().Name);
                return;
            }
            if (op != "+") { SyncLog("OBJ apply fail: unknown op " + op); return; }
            if (existing != null) { SyncLog("OBJ apply skip +: already here"); return; }
            ResourceKey key;
            if (!ParseKey(p, 4, out key)) { SyncLog("OBJ apply fail +: bad resource key"); return; }
            // Like Sims3Online: make it out of the world, place it, then add it to the world.
            GameObject obj = GlobalFunctions.CreateObjectOutOfWorld(key) as GameObject;
            string how = "out of world";
            if (obj == null) { obj = GlobalFunctions.CreateObject(key, pos, level, fwd) as GameObject; how = "CreateObject"; }
            if (obj == null) { SyncLog("OBJ apply fail +: couldn't create " + key.InstanceId.ToString("X")); return; }
            obj.SetPosition(pos);
            obj.SetForward(fwd);
            if (!obj.InWorld) obj.AddToWorld();
            RegisterNetId(netId, obj.ObjectId.Value);
            SyncLog("OBJ apply ok + " + obj.GetType().Name + " via " + how + (obj.InWorld ? ", in world" : ", NOT in world"));
        }

        private static bool ParsePos3(string text, out Vector3 v)
        {
            v = Vector3.Zero;
            string[] c = text.Split(';');
            float x, y, z;
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.NumberStyles st = System.Globalization.NumberStyles.Float;
            if (c.Length != 3 || !float.TryParse(c[0], st, inv, out x) || !float.TryParse(c[1], st, inv, out y) || !float.TryParse(c[2], st, inv, out z)) return false;
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z)) return false;
            v = new Vector3(x, y, z);
            return true;
        }

        private static bool ParseFwd(string text, out Vector3 v)
        {
            v = new Vector3(0f, 0f, 1f);
            string[] p = text.Split(';');
            float x, z;
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            if (p.Length != 2 || !float.TryParse(p[0], System.Globalization.NumberStyles.Float, inv, out x)
                || !float.TryParse(p[1], System.Globalization.NumberStyles.Float, inv, out z)) return false;
            v = new Vector3(x, 0f, z);
            return true;
        }

        // ---------- round 12c: finding an object on the other PC ----------

        // "lot;x;y;z;inst.type.group;TypeName" of an object target.
        private static string ObjectHint(Sims3.Gameplay.Interfaces.IGameObject target)
        {
            GameObject o = target as GameObject;
            if (o == null) return null;
            ulong lotId = o.LotCurrent != null ? o.LotCurrent.LotId : 0;
            Vector3 p = o.Position;
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            return lotId.ToString(inv) + ";" + p.x.ToString("0.##", inv) + ";" + p.y.ToString("0.##", inv) + ";" + p.z.ToString("0.##", inv)
                + ";" + KeyText(o.GetResourceKey()) + ";" + o.GetType().Name;
        }

        // NetId -> our own ObjectId (same save: often equal across PCs, and covers objects bought in buy mode and synced) ->
        // fallback: same lot, same type or resource key, nearest to where it stood on the sender's PC (within 3 m).
        private static Sims3.Gameplay.Interfaces.IGameObject ResolveObject(ulong netId, string hint)
        {
            GameObject found = netId != 0 ? FindObject(netId) : null;
            if (found != null) { SyncLog("OBJ resolve: via netid " + netId); return found; }
            if (netId != 0)
            {
                GameObject byId = GameObject.GetObject(new ObjectGuid(netId));
                if (byId != null && !byId.HasBeenDestroyed && !(byId is Sims3.Gameplay.Actors.Sim)) { SyncLog("OBJ resolve: via objid " + netId); return byId; }
            }
            if (hint == null) { SyncLog("OBJ resolve: fail, netid " + netId + " unknown and no hint (old sender)"); return null; }
            string[] h = hint.Split(';');
            ulong lotId; Vector3 pos;
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            float x, y, z;
            if (h.Length < 6 || !ulong.TryParse(h[0], out lotId) || !float.TryParse(h[1], System.Globalization.NumberStyles.Float, inv, out x)
                || !float.TryParse(h[2], System.Globalization.NumberStyles.Float, inv, out y) || !float.TryParse(h[3], System.Globalization.NumberStyles.Float, inv, out z))
            { SyncLog("OBJ resolve: fail, bad hint " + hint); return null; }
            pos = new Vector3(x, y, z);
            ResourceKey key;
            ParseKey(h[4].Split('.'), 0, out key);
            string typeName = h[5];
            GameObject best = null;
            float bestDist = 3f;
            int scanned = 0;
            foreach (GameObject o in Sims3.Gameplay.Queries.GetObjects<GameObject>())
            {
                if (o == null || o.HasBeenDestroyed || o is Sims3.Gameplay.Actors.Sim || o is Sims3.Gameplay.Core.Lot) continue;
                ulong l = o.LotCurrent != null ? o.LotCurrent.LotId : 0;
                if (l != lotId) continue;
                scanned++;
                if (o.GetType().Name != typeName && !(o.GetResourceKey() == key)) continue;
                float d = (o.Position - pos).Length();
                if (o.GetType().Name == typeName) d *= 0.5f;   // prefer the same type
                if (d < bestDist) { bestDist = d; best = o; }
            }
            if (best == null) { SyncLog("OBJ resolve: fail, no " + typeName + " within 3 m (" + scanned + " objects on lot " + lotId + ")"); return null; }
            if (netId != 0) RegisterNetId(netId, best.ObjectId.Value);   // remember the pairing for next time
            SyncLog("OBJ resolve: via fallback " + best.GetType().Name + " at " + bestDist.ToString("0.0", inv) + " m");
            return best;
        }
    }
}
