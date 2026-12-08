using System;
using System.IO;
using System.IO.Compression;

namespace TS3CoOp.Net
{
    // Where co-op saves live on a player's PC, and unpacking a received save there safely.
    public static class SaveFolder
    {
        public const string Session = "TS3CoOp_Session.sims3";   // what the launcher plays
        public const string Resync = "TS3CoOp_Resync.sims3";     // a fresh save that arrived while the game was running
        const int MaxZipEntries = 10000;   // a real save has a few hundred files at most

        public static string SavesPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Electronic Arts", "The Sims 3", "Saves");
        }

        // Unpacks into whichever of our two folders the game does NOT have open (never overwrite a loaded save).
        // The previous copy of that folder becomes "<name>_backup", without .sims3 so the game doesn't list it. Returns the folder name.
        public static string Unpack(byte[] zip, string loadedNow)
        {
            string name = string.Equals(loadedNow, Session, StringComparison.OrdinalIgnoreCase) ? Resync : Session;
            string saves = SavesPath();
            string target = Path.Combine(saves, name);
            string temp = target + ".incoming";
            string backup = Path.Combine(saves, Path.GetFileNameWithoutExtension(name) + "_backup");

            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            Extract(zip, temp);   // unpack beside it first, so a broken download never touches the old copy
            if (Directory.Exists(target))
            {
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                Directory.Move(target, backup);
            }
            Directory.Move(temp, target);
            return name;
        }

        // Unpacks the zip into a folder, refusing anything that tries to escape it.
        static void Extract(byte[] data, string to)
        {
            string root = Path.GetFullPath(to) + Path.DirectorySeparatorChar;
            using (ZipArchive zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > MaxZipEntries) throw new InvalidDataException("too many files");
                long total = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    string target = Path.GetFullPath(Path.Combine(to, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("a file points outside the save folder: " + entry.FullName);
                    total += entry.Length;
                    if (total > Protocol.MaxSaveSize) throw new InvalidDataException("the save unpacks too big");
                    if (entry.FullName.EndsWith("/")) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, false);
                }
            }
        }
    }
}