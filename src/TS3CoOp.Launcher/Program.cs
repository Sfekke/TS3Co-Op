using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace TS3CoOp.Launcher
{
    internal class Program
    {
        // The fixed name every co-op session is copied to. This is also the ONLY folder the launcher may delete.
        const string SessionSave = "TS3CoOp_Session.sims3";
        const string GameExe = "Sims3Launcher.exe";

        static int Main(string[] args)
        {
            string saveName = GetArg(args, "--save");
            if (saveName == null)
                return Fail("Usage: TS3CoOp.Launcher --save \"<Name.sims3>\" [--game \"<path to Game\\Bin>\"]");

            // A path you pass in yourself wins. Otherwise ask the registry.
            string gameBin = GetArg(args, "--game") ?? FindGameBin();
            if (gameBin == null)
                return Fail("Couldn't find the game. Pass --game \"<path to Game\\Bin>\".");
            Console.WriteLine("Game: " + gameBin);

            string exe = Path.Combine(gameBin, GameExe);
            if (!File.Exists(exe)) return Fail("Can't find " + exe);

            // Copying a save the game has open can corrupt it, so the game must be closed.
            if (Process.GetProcessesByName("Sims3Launcher").Length > 0 || Process.GetProcessesByName("TS3W").Length > 0)
                return Fail("The game is already running. Close it first.");

            string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Electronic Arts", "The Sims 3", "Saves");
            string source = Path.Combine(saves, saveName);
            string session = Path.Combine(saves, SessionSave);

            if (!Directory.Exists(source)) return Fail("Save not found: " + source);
            if (Path.GetFileName(source) == SessionSave) return Fail("Pick a normal save, not the session copy itself.");

            // Remove the previous session copy. Only ever this one exact folder.
            if (Directory.Exists(session))
            {
                Console.WriteLine("Removing old session copy...");
                Directory.Delete(session, true);
            }

            Console.WriteLine("Copying " + saveName + " to " + SessionSave + "...");
            CopyFolder(source, session);

            Console.WriteLine("Starting the game...");
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-worldFile:\"" + SessionSave + "\"",
                WorkingDirectory = gameBin,   // the game expects to start from its own Bin folder
                UseShellExecute = false
            });
            return 0;
        }

        // Steam writes the install path under "Sims(Steam)". EA app and disc versions need to be tested to verify install location.
        static string FindGameBin()
        {
            if (!OperatingSystem.IsWindows()) return null;   // the registry is Windows only, Linux comes later

            // The 32-bit view is what regedit shows as WOW6432Node, because the game is a 32-bit program.
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
            using (RegistryKey key = hklm.OpenSubKey(@"SOFTWARE\Sims(Steam)\The Sims 3"))
            {
                string dir = key?.GetValue("Install Dir") as string;
                if (dir == null) return null;

                string bin = Path.Combine(dir, "Game", "Bin");
                return Directory.Exists(bin) ? bin : null;
            }
        }

        // Copies a folder and everything in it.
        static void CopyFolder(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            foreach (string dir in Directory.GetDirectories(from))
                CopyFolder(dir, Path.Combine(to, Path.GetFileName(dir)));
        }

        // Finds "--name value" in the arguments, or null if it isn't there.
        static string GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }

        static int Fail(string message)
        {
            Console.WriteLine("TS3CoOp.Launcher : error : " + message);
            return 1;
        }
    }
}