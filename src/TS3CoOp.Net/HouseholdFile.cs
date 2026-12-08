using System;
using System.IO;

namespace TS3CoOp.Net
{
    // A household a player made, as the file the game exported into its library ("save to library").
    // The client's bridge finds and reads it; the host's bridge writes it into the host's library, where the mod imports it.
    public static class HouseholdFile
    {
        public static string LibraryPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Electronic Arts", "The Sims 3", "Library");
        }

        // The game's package name can be a full path or only a name, with or without extension. Null if there's no such file.
        public static string? Find(string package)
        {
            if (package.Length == 0 || package.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
            if (Path.IsPathRooted(package)) return File.Exists(package) ? package : null;
            string name = Path.GetFileName(package);   // only a name, never a path
            // ".package" first: the game's library ("save to library", ExportBin) is .package files; .sims3pack is the Exports/share format.
            foreach (string candidate in new[] { name, name + ".package", name + ".sims3pack" })
            {
                string path = Path.Combine(LibraryPath(), candidate);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        // Only these two: anything else could be something the game shouldn't load.
        public static string SafeExtension(string extension)
        {
            return string.Equals(extension, ".package", StringComparison.OrdinalIgnoreCase) ? ".package" : ".sims3pack";
        }

        // Writes "TS3CoOp_<player><ext>" into the library, through a temp file so the game never sees half of it. Returns the file name.
        public static string Store(byte[] data, string player, string extension)
        {
            string safe = "";
            foreach (char ch in player) safe += char.IsLetterOrDigit(ch) ? ch : '_';
            if (safe.Length == 0) safe = "player";
            string name = "TS3CoOp_" + safe + SafeExtension(extension);
            string folder = LibraryPath();
            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, name);
            string temp = target + ".incoming";
            File.WriteAllBytes(temp, data);
            File.Move(temp, target, true);
            return name;
        }
    }
}
