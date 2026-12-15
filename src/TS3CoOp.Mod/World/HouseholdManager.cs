using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        private static bool sAnyEditTownSnapshot = false;              // sHouseholdsBefore came from WatchAnyEditTown, not from our "new household" menu
        private static DateTime sAnyEditTownStopAt = DateTime.MaxValue;  // back in live mode: stop looking at this time

        // Client, twice a second: any Edit Town (the game's own button, Change Active Household, ours) remembers the households
        // it started with, so one made or moved in there goes to the host after the return (FindNewHousehold -> NEWHH), like
        // our "new household" path. Back in live mode we look for 20 s, then stop: households made later by the game aren't ours.
        private static void WatchAnyEditTown()
        {
            if (Mailbox.ReadInt(Mailbox.FollowSeqOffset) == 0) return;   // the host: its world is the one everyone gets
            object state = Sims3.Gameplay.GameStates.GetInWorldSubState();
            if (state is Sims3.Gameplay.EditTownState)
            {
                if (sHouseholdsBefore == null)
                {
                    sHouseholdsBefore = new System.Collections.Generic.Dictionary<ulong, bool>();
                    foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
                        if (h != null) sHouseholdsBefore[h.HouseholdId] = true;
                    sAnyEditTownSnapshot = true;
                }
                sAnyEditTownStopAt = DateTime.MaxValue;
            }
            else if (sAnyEditTownSnapshot && state is Sims3.Gameplay.LiveModeState)
            {
                if (sHouseholdsBefore == null) { sAnyEditTownSnapshot = false; return; }   // found one and asked about it
                if (sAnyEditTownStopAt == DateTime.MaxValue) sAnyEditTownStopAt = DateTime.Now.AddSeconds(20);
                else if (DateTime.Now >= sAnyEditTownStopAt)
                {
                    sHouseholdsBefore = null;
                    sAnyEditTownSnapshot = false;
                    sAnyEditTownStopAt = DateTime.MaxValue;
                }
            }
        }

        // Client: a household that wasn't there before, with a home and Sims, is the one the player made. Ask about it in a task.
        private static void FindNewHousehold()
        {
            foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
            {
                if (h == null || sHouseholdsBefore.ContainsKey(h.HouseholdId)) continue;
                if (h.LotHome == null || h.SimDescriptions.Count == 0) continue;   // still being made, or waiting in the bin without a lot
                sHouseholdsBefore = null;   // found it, stop looking
                sNewHousehold = h;
                sNewHouseholdTaskOpen = true;
                StartTask(new Sims3.UI.Function(SendNewHousehold));
                return;
            }
        }

        // Client: ask, then export the household to the game's library; the bridge sends the file to the host.
        private static void SendNewHousehold()
        {
            try
            {
                Sims3.Gameplay.CAS.Household h = sNewHousehold;
                if (h == null || h.LotHome == null) return;
                // No question: a household only on our PC would desync everyone. It always goes to the host.
                string error = ExportAndSend(h);
                Notify(error == null ? "Sending " + h.Name + " to the host..." : "Couldn't send " + h.Name + ": " + error);
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sNewHouseholdTaskOpen = false; }
        }

        // "C|NEWHH|lotId|funds|package|name" for our bridge. We send the funds too: the exported copy gets the lot's value added.
        // Returns null when it's on its way, otherwise why not.
        private static string ExportAndSend(Sims3.Gameplay.CAS.Household h)
        {
            int funds = h.FamilyFunds;
            ulong lotId = h.LotHome.LotId;
            string package = Sims3.Gameplay.Core.Bin.Singleton.ExportHousehold(h, false);   // the game's own "save to library"
            if (package == null || package.Length == 0) return "the game couldn't export it";
            string text = "C|NEWHH|" + lotId + "|" + funds + "|" + package + "|" + h.Name.Replace('|', ' ');
            if (text.Length > Mailbox.MaxActionText) return "the file name is too long: " + package;
            Mailbox.QueueAction(text);
            return null;
        }

        // Client: the host couldn't add it. Try again (the household is still here), or undo it with a fresh save from the host.
        private static void AskRetryHousehold()
        {
            try
            {
                string why = sNewHouseholdFailed;
                sNewHouseholdFailed = null;
                if (why == null) return;
                Sims3.Gameplay.CAS.Household h = sNewHousehold;
                if (h == null || h.LotHome == null || !Sims3.Gameplay.CAS.Household.sHouseholdList.Contains(h))
                {
                    Notify("The host couldn't add your household: " + why);
                    return;
                }
                if (TwoButtonDialog.Show("The host couldn't add " + h.Name + ": " + why, "Try again", "Undo it (fresh save)"))
                {
                    string error = ExportAndSend(h);
                    if (error != null) Notify("Couldn't send " + h.Name + ": " + error);
                }
                else Mailbox.QueueAction("C|RESYNC");   // the host's world replaces ours, so we match everyone again
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sNewHouseholdTaskOpen = false; }
        }

        // Host: a player sent a household they made. Ask, then add it. Any failure goes back to them with the reason.
        private static void AddOfferedHousehold()
        {
            string offer = sHouseholdOffer;
            sHouseholdOffer = null;
            string player = null;
            try
            {
                if (offer == null) return;
                string[] p = offer.Split(new char[] { '|' }, 5);   // player|lotId|funds|file|name
                ulong lotId;
                int funds;
                if (p.Length < 5 || !ulong.TryParse(p[1], out lotId) || !int.TryParse(p[2], out funds)) return;   // never trust what comes in from outside
                player = p[0];
                Sims3.Gameplay.Core.Lot lot = Sims3.Gameplay.Core.LotManager.GetLot(lotId);
                string where = lot != null && lot.Name != null && lot.Name.Length > 0 ? " on " + lot.Name : "";
                string error = "the host said no";
                if (TwoButtonDialog.Show(player + " made a new household, " + p[4] + ". Move it in" + where
                    + " and send everyone a fresh save?", "Yes", "No"))
                    error = AddHousehold(lot, funds, p[3], player);
                if (error != null) Mailbox.QueueAction("C|HHFAIL|" + player + "|" + error);
            }
            catch (Exception ex)
            {
                if (player != null) Mailbox.QueueAction("C|HHFAIL|" + player + "|" + ex.GetType().Name);
                ShowError(ex);
            }
            finally { sNewHouseholdTaskOpen = false; }
        }

        // Host: import the file from the library, move the household in on the player's lot, and tell the server "C|HHDONE|player|id|name".
        // The server then saves and sends the fresh save; the player's mod switches to the household after loading it.
        // Returns null when it worked, otherwise why not.
        private static string AddHousehold(Sims3.Gameplay.Core.Lot lot, int funds, string file, string player)
        {
            if (lot == null || !lot.IsResidentialLot || lot.Household != null) return "that lot isn't free on the host";
            Sims3.SimIFace.CustomContent.ExportBin.RefreshExportBin();   // again: the bridge may have written the file after HHASK's refresh
            string[] infos = Sims3.SimIFace.CustomContent.ExportBin.GetPackageNames();
            string info = FindExportPackage(file, infos);
            if (info == null)
            {
                ImportLog("file " + file + " not in the library list. The list (" + (infos == null ? "null" : infos.Length.ToString()) + "): " + LibraryList(infos));
                return "the host's game can't see " + file + " in its library";
            }
            string package = LibraryName(info);   // the game's own name for it, e.g. "TS3CoOp_Testy.package"
            bool hasLot = LibraryHasLot(info);
            Sims3.Gameplay.Core.Bin bin = Sims3.Gameplay.Core.Bin.Singleton;
            int before = bin.Households.Count;
            bool imported = bin.ImportHouseholdFromExportBin(package);   // Bin -> DownloadContent.ImportHouseholdContentsFromExportBin(name)
            int after = bin.Households.Count;
            ImportLog("file " + file + " -> library name " + package + (hasLot ? " (with a lot)" : " (household only)")
                + ", ImportHouseholdFromExportBin=" + imported + ", bin households " + before + "->" + after);
            Sims3.Gameplay.Core.HouseholdContents contents = null;
            if (imported && after > before) contents = bin.Households[after - 1];   // the import adds it at the end
            else if (hasLot) contents = ImportWithLot(info);   // a household saved with its lot: the game's Edit Town way
            if (contents == null || contents.Household == null)
                return "the host's game couldn't read " + package + " (import " + imported + ", " + before + "->" + after + ")";

            Sims3.Gameplay.Actors.Sim hostSim = Sims3.Gameplay.Actors.Sim.ActiveActor;
            Sims3.SimIFace.Vector3 spot = lot.EntryPoint();   // by the front door; a lot without one: its middle
            if (!IsRealPoint(spot)) spot = lot.GetCenterPosition();
            bool placed = bin.PlaceHousehold(contents, lot, spot);
            // Placing selects one of the new Sims. The host keeps playing its own household.
            if (hostSim != null && !hostSim.HasBeenDestroyed) Sims3.Gameplay.Core.PlumbBob.ForceSelectActor(hostSim);
            Sims3.Gameplay.CAS.Household h = contents.Household;
            if (!placed || h == null) return "the host's game couldn't move them in";

            if (funds >= 0) h.SetFamilyFunds(funds);   // what the player had after buying the lot, not the export's padded amount
            bool deleted = Sims3.SimIFace.CustomContent.ExportBin.DeleteExportBinPackage(package);   // our copy in the library isn't needed any more
            ImportLog(h.Name + " moved in (" + h.SimDescriptions.Count + " Sims), library copy deleted=" + deleted);
            Mailbox.QueueAction("C|HHDONE|" + player + "|" + h.HouseholdId + "|" + h.Name.Replace('|', ' '));
            return null;
        }

        // ExportBin.GetPackageNames() doesn't return names: each entry is the game's info line for one library item (BinCommon.GetPackage
        // reads it). Sections split by \u0019: [0] "packageName\u001ddownloadType\u001dmodifiedHex", [1] the lot (a real lot when its first
        // field is longer than 1), [2] the household (contentId, export date, name, Sim count, ...). Only [0][0] is the package name,
        // which is what ImportHouseholdFromExportBin and DeleteExportBinPackage want (with ".package").
        private static string LibraryName(string info)
        {
            if (info == null) return "";
            int end = info.IndexOf('\u0019');
            string first = end >= 0 ? info.Substring(0, end) : info;
            end = first.IndexOf('\u001d');
            return end >= 0 ? first.Substring(0, end) : first;
        }

        private static bool LibraryHasLot(string info)
        {
            string[] sections = info.Split('\u0019');
            return sections.Length == 3 && sections[1].Split('\u001d')[0].Length > 1;
        }

        // "TS3CoOp_Testy.package", "C:\...\TS3CoOp_Testy.package" and "TS3CoOp_Testy" all give "ts3coop_testy".
        private static string LibraryStem(string name)
        {
            int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
            if (slash >= 0) name = name.Substring(slash + 1);
            int dot = name.LastIndexOf('.');
            if (dot > 0) name = name.Substring(0, dot);
            return name.ToLower();
        }

        // The library entry for a file the bridge put into the library. The same name first, then a name that contains it. Null if not there.
        private static string FindExportPackage(string file, string[] infos)
        {
            string stem = LibraryStem(file);
            if (stem.Length == 0 || infos == null) return null;
            foreach (string info in infos)
                if (info != null && LibraryStem(LibraryName(info)) == stem) return info;
            foreach (string info in infos)
                if (info != null && LibraryStem(LibraryName(info)).IndexOf(stem) >= 0) return info;
            return null;
        }

        // The package names in the library, for the log (at most 12).
        private static string LibraryList(string[] infos)
        {
            if (infos == null || infos.Length == 0) return "(empty)";
            string list = "";
            for (int i = 0; i < infos.Length && i < 12; i++) list += (i > 0 ? ", " : "") + LibraryName(infos[i]);
            if (infos.Length > 12) list += ", ...";
            return list;
        }

        // A household saved together with its lot: what Edit Town's library does for it (BinCommon.GetPackage, then
        // ExportBinContents.Import). BinCommon is internal, so by reflection. Null when it didn't work.
        private static Sims3.Gameplay.Core.HouseholdContents ImportWithLot(string info)
        {
            try
            {
                Type common = typeof(Sims3.Gameplay.Core.Bin).Assembly.GetType("Sims3.Gameplay.BinCommon");
                System.Reflection.MethodInfo get = common == null ? null : common.GetMethod("GetPackage",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Sims3.Gameplay.ExportBinContents entry = get == null ? null : get.Invoke(null, new object[] { info }) as Sims3.Gameplay.ExportBinContents;
                if (entry == null) { ImportLog("lot import: the game couldn't read the library entry"); return null; }
                entry.Import(true);
                Sims3.Gameplay.Core.HouseholdContents contents = entry.HouseholdContents;
                ImportLog("lot import: type " + entry.Type + ", household " + (contents != null && contents.Household != null ? "read" : "not read"));
                return contents;
            }
            catch (Exception ex) { ImportLog("lot import failed: " + ex.GetType().Name + " " + ex.Message); return null; }
        }

        // Host: one step of adding a household, as a notification and as a line our bridge writes to its log ("To the server: HHLOG|...";
        // the server ignores HHLOG).
        private static void ImportLog(string text)
        {
            Notify("TS3Co-Op household import: " + text);
            string line = "C|HHLOG|" + text.Replace('|', '/').Replace('\n', ' ');
            if (line.Length > Mailbox.MaxActionText) line = line.Substring(0, Mailbox.MaxActionText);
            Mailbox.QueueAction(line);
        }
    }
}
