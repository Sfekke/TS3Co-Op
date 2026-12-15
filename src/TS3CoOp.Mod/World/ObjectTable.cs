using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // A name for an object that both games agree on after loading the same save: lot, type, position, floor and facing.
        // Numbers are rounded and written as whole numbers, so a float wobble or a decimal comma can't make two PCs disagree.
        private static string ObjectKey(Sims3.Gameplay.Interfaces.IGameObject obj)
        {
            if (obj == null) return "none";

            System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;

            // Which lot it stands on. 0 means "not on a lot" (the street, the world).
            ulong lotId = 0;
            Sims3.Gameplay.Core.Lot lot = obj.LotCurrent;
            if (lot != null) lotId = lot.LotId;

            // Position in hundredths: 1.234 becomes 123.
            Sims3.SimIFace.Vector3 position = obj.Position;
            int x = (int)Math.Round(position.x * 100f);
            int y = (int)Math.Round(position.y * 100f);
            int z = (int)Math.Round(position.z * 100f);

            // Facing, in tenths. Only x and z, because objects turn on the floor and not upside down.
            Sims3.SimIFace.Vector3 forward = obj.ForwardVector;
            int fx = (int)Math.Round(forward.x * 10f);
            int fz = (int)Math.Round(forward.z * 10f);

            return "L" + lotId.ToString(invariant)
                + "|" + obj.GetType().FullName
                + "|" + x.ToString(invariant) + "," + y.ToString(invariant) + "," + z.ToString(invariant)
                + "|lv" + obj.Level.ToString(invariant)
                + "|f" + fx.ToString(invariant) + "," + fz.ToString(invariant);
        }

        // FNV-1a, 64 bit: a simple hash we write ourselves. string.GetHashCode is allowed to differ between PCs and game versions.
        private static ulong Fnv64(string text)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;   // FNV offset basis
                for (int i = 0; i < text.Length; i++)
                {
                    hash ^= (ulong)text[i];
                    hash *= 1099511628211UL;   // FNV prime
                }
                return hash;
            }
        }

        private static void ClearObjectTable()
        {
            sObjectsByNetId.Clear();
            sNetIdByObjectId.Clear();
            sObjectTableBuilt = false;
        }

        // Builds the table the first time we're in live mode after a world load. Never runs again until the next load.
        private static void BuildObjectTableOnce()
        {
            if (sObjectTableBuilt) return;
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;   // wait until the lot is really up
            sObjectTableBuilt = true;   // set first, so an error below can't make us retry twice a second

            try
            {
                DateTime started = DateTime.Now;
                System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;

                sObjectsByNetId.Clear();
                sNetIdByObjectId.Clear();
                System.Collections.Generic.Dictionary<ulong, bool> duplicates = new System.Collections.Generic.Dictionary<ulong, bool>();
                System.Collections.Generic.Dictionary<ulong, string> duplicateTexts = new System.Collections.Generic.Dictionary<ulong, string>();
                System.Collections.Generic.Dictionary<ulong, int> duplicateCounts = new System.Collections.Generic.Dictionary<ulong, int>();
                int skipped = 0;
                int leftOut = 0;

                // Why objects were skipped. Each object counts under the first reason that matches.
                int skipDestroyed = 0;
                int skipSim = 0;
                int skipLot = 0;
                int skipNotInWorld = 0;
                int skipInventory = 0;
                int skipCarried = 0;

                Sims3.Gameplay.Abstracts.GameObject[] all = Sims3.Gameplay.Queries.GetObjects<Sims3.Gameplay.Abstracts.GameObject>();
                foreach (Sims3.Gameplay.Abstracts.GameObject obj in all)
                {
                    if (obj == null || obj.HasBeenDestroyed) { skipped++; skipDestroyed++; continue; }
                    if (obj is Sims3.Gameplay.Actors.Sim) { skipped++; skipSim++; continue; }   // Sims have their own IDs
                    if (obj is Sims3.Gameplay.Core.Lot) { skipped++; skipLot++; continue; }     // lots are objects too
                    if (!obj.InWorld) { skipped++; skipNotInWorld++; continue; }
                    if (obj.InInventory) { skipped++; skipInventory++; continue; }
                    if (obj.Parent is Sims3.Gameplay.Actors.Sim) { skipped++; skipCarried++; continue; }   // carried: its position follows the Sim

                    string key = ObjectKey(obj);
                    ulong netId = Fnv64(key);

                    if (duplicates.ContainsKey(netId))
                    {
                        leftOut++;   // a third (or fourth...) object with the same key
                        duplicateCounts[netId] = duplicateCounts[netId] + 1;
                        continue;
                    }
                    if (sObjectsByNetId.ContainsKey(netId))
                    {
                        // Two objects share this key, so we can't tell them apart. Leave both out, so we never pair the wrong ones.
                        sObjectsByNetId.Remove(netId);
                        duplicates[netId] = true;
                        duplicateTexts[netId] = DescribeKey(key, obj);
                        duplicateCounts[netId] = 2;
                        leftOut += 2;
                        continue;
                    }
                    sObjectsByNetId.Add(netId, obj.ObjectId);
                }

                // The other direction, for "which NetId does this object have?", and a checksum over all NetIds.
                // Addition and XOR don't care about order, so both PCs get the same checksum if they hold the same NetIds.
                ulong sumCheck = 0;
                ulong xorCheck = 0;
                foreach (System.Collections.Generic.KeyValuePair<ulong, Sims3.SimIFace.ObjectGuid> pair in sObjectsByNetId)
                {
                    sNetIdByObjectId[pair.Value.Value] = pair.Key;
                    unchecked
                    {
                        sumCheck += pair.Key;
                        xorCheck ^= pair.Key;
                    }
                }

                double milliseconds = (DateTime.Now - started).TotalMilliseconds;

                StyledNotification.Show(new StyledNotification.Format("Object table: " + sObjectsByNetId.Count + " objects, "
                    + duplicates.Count + " duplicate keys (" + leftOut + " objects left out), " + skipped + " skipped, built in "
                    + (int)milliseconds + " ms"
                    + "\nchecksum sum " + sumCheck.ToString("X16", invariant) + " xor " + xorCheck.ToString("X16", invariant)
                    + "\nskipped: Sims " + skipSim + ", lots " + skipLot + ", not in world " + skipNotInWorld
                    + ", inventory " + skipInventory + ", carried by Sim " + skipCarried + ", destroyed " + skipDestroyed,
                    StyledNotification.NotificationStyle.kSystemMessage));

                // Second notification: what the duplicate keys are. Sorted, so the order is the same on both PCs.
                System.Collections.Generic.List<string> dupeLines = new System.Collections.Generic.List<string>();
                foreach (System.Collections.Generic.KeyValuePair<ulong, string> pair in duplicateTexts)
                {
                    dupeLines.Add(pair.Value + " x" + duplicateCounts[pair.Key]);
                }
                dupeLines.Sort(StringComparer.Ordinal);
                if (dupeLines.Count > 0)
                {
                    string dupeText = "Dupes:";
                    int shown = 0;
                    foreach (string line in dupeLines)
                    {
                        if (shown == 10)
                        {
                            dupeText += "\n... and " + (dupeLines.Count - shown) + " more";
                            break;
                        }
                        dupeText += "\n" + line;
                        shown++;
                    }
                    StyledNotification.Show(new StyledNotification.Format(dupeText, StyledNotification.NotificationStyle.kSystemMessage));
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        // Short text for a duplicate key: the type's short name, the rounded position and the floor.
        // key looks like L<lot>|<type full name>|<x>,<y>,<z>|lv<level>|f<fx>,<fz>. A '|' never appears inside those parts.
        private static string DescribeKey(string key, Sims3.Gameplay.Abstracts.GameObject obj)
        {
            string position = "?";
            string level = "?";
            string[] parts = key.Split('|');
            if (parts.Length >= 4)
            {
                position = parts[2];
                level = parts[3];
            }
            return obj.GetType().Name + " at " + position + " " + level;
        }

        // The NetId of a local object as text, for the popup.
        private static string NetIdText(Sims3.Gameplay.Interfaces.IGameObject obj)
        {
            if (!sObjectTableBuilt) return "table not built yet";
            ulong netId;
            if (obj != null && sNetIdByObjectId.TryGetValue(obj.ObjectId.Value, out netId)) return netId.ToString();
            return "not in table";
        }

        // The local object for a NetId, or null if we don't know it (or it's gone). For replaying object actions later.
        public static Sims3.Gameplay.Abstracts.GameObject FindObject(ulong netId)
        {
            Sims3.SimIFace.ObjectGuid guid;
            if (!sObjectsByNetId.TryGetValue(netId, out guid)) return null;
            Sims3.Gameplay.Abstracts.GameObject obj = Sims3.Gameplay.Abstracts.GameObject.GetObject(guid);
            if (obj == null || obj.HasBeenDestroyed) return null;
            return obj;
        }
    }
}
