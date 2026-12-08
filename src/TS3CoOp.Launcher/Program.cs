using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32;
using TS3CoOp.Net;

namespace TS3CoOp.Launcher
{
    internal class Program
    {
        // The fixed name every co-op session is copied to. This is also the ONLY folder the launcher may delete.
        const string SessionSave = "TS3CoOp_Session.sims3";
        const string GameExe = "Sims3Launcher.exe";
        const int MaxZipEntries = 10000;   // a real save has a few hundred files at most

        static int Main(string[] args)
        {
            string? saveName = GetArg(args, "--save");   // play a save from your own disk
            string? join = GetArg(args, "--join");       // or download one from a server: "host" or "host:port"
            string name = GetArg(args, "--name") ?? Environment.UserName;
            if ((saveName == null) == (join == null))
                return Fail("Usage: TS3CoOp.Launcher --save \"<Name.sims3>\" | --join <host[:port]> [--name <name>] [--game \"<path to Game\\Bin>\"]");

            // A path you pass in yourself wins. Otherwise ask the registry.
            string? gameBin = GetArg(args, "--game") ?? FindGameBin();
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
            string session = Path.Combine(saves, SessionSave);

            if (join != null)
            {
                // Download first, so a failed download leaves your old session copy alone.
                byte[]? zip;
                try { zip = DownloadSave(join, name); }
                catch (Exception e) { return Fail("Download failed: " + e.Message); }
                if (zip == null) return Fail("No world (the server's reason is above): the host said no, its game never connected, or the join was cancelled.");

                RemoveSession(session);
                try { ExtractSave(zip, session); }
                catch (Exception e) { return Fail("The downloaded save was refused: " + e.Message); }
                Console.WriteLine("World downloaded.");
            }
            else
            {
                string source = Path.Combine(saves, saveName!);
                if (!Directory.Exists(source)) return Fail("Save not found: " + source);
                if (Path.GetFileName(source) == SessionSave) return Fail("Pick a normal save, not the session copy itself.");

                RemoveSession(session);
                Console.WriteLine("Copying " + saveName + " to " + SessionSave + "...");
                CopyFolder(source, session);
            }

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

        // Remove the previous session copy. Only ever this one exact folder.
        static void RemoveSession(string session)
        {
            if (Directory.Exists(session))
            {
                Console.WriteLine("Removing old session copy...");
                Directory.Delete(session, true);
            }
        }

        // Asks the server for its world and collects the pieces in memory. Returns null if it has none.
        static byte[]? DownloadSave(string server, string name)
        {
            string host = server;
            int port = Protocol.DefaultPort;
            int colon = server.LastIndexOf(':');
            if (colon > 0 && int.TryParse(server.Substring(colon + 1), out int parsed))
            {
                host = server.Substring(0, colon);
                port = parsed;
            }

            using (TcpClient tcp = new TcpClient(host, port))
            {
                NetworkStream stream = tcp.GetStream();
                Protocol.Write(stream, MessageType.SaveRequest, name);   // our name, so the host's question can say who wants in
                Console.WriteLine("Connected to " + host + ":" + port + ", asking for the world...");

                MemoryStream? zip = null;
                long expected = 0;
                while (Protocol.TryRead(stream, out MessageType type, out byte[] payload))
                {
                    if (type == MessageType.SaveBegin)
                    {
                        if (!long.TryParse(Encoding.UTF8.GetString(payload), out expected) || expected < 0 || expected > Protocol.MaxSaveSize)
                            throw new InvalidDataException("bad save size");
                        if (expected == 0) return null;
                        zip = new MemoryStream((int)expected);
                    }
                    else if (type == MessageType.SaveChunk)
                    {
                        if (zip == null) throw new InvalidDataException("save data arrived before the size");
                        if (zip.Length + payload.Length > expected) throw new InvalidDataException("the server sent more than it announced");
                        zip.Write(payload, 0, payload.Length);
                        Console.Write("\rDownloading: " + (zip.Length * 100 / expected) + "%   ");
                    }
                    else if (type == MessageType.SaveEnd)
                    {
                        Console.WriteLine();
                        if (zip == null || zip.Length != expected) throw new InvalidDataException("the save is incomplete");
                        return zip.ToArray();
                    }
                    else if (type == MessageType.Chat)
                        Console.WriteLine(Encoding.UTF8.GetString(payload));   // the server says what's going on ("waiting for the host...")
                    // anything else gets ignored while downloading
                }
                throw new IOException("the server hung up during the download");
            }
        }

        // Unpacks the zip into the session folder, refusing anything that tries to escape it.
        static void ExtractSave(byte[] data, string to)
        {
            string root = Path.GetFullPath(to) + Path.DirectorySeparatorChar;
            using (ZipArchive zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read))
            {
                if (zip.Entries.Count > MaxZipEntries) throw new InvalidDataException("too many files");

                long total = 0;
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    // Where would this file really end up? It has to be inside the session folder.
                    string target = Path.GetFullPath(Path.Combine(to, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("a file points outside the save folder: " + entry.FullName);

                    total += entry.Length;
                    if (total > Protocol.MaxSaveSize) throw new InvalidDataException("the save unpacks too big");

                    if (entry.FullName.EndsWith("/")) { Directory.CreateDirectory(target); continue; }   // a folder
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, false);   // false: never overwrite
                }
            }
        }

        // Steam writes the install path under "Sims(Steam)". EA app and disc versions come later.
        static string? FindGameBin()
        {
            if (!OperatingSystem.IsWindows()) return null;   // the registry is Windows only, Linux comes later

            // The 32-bit view is what regedit shows as WOW6432Node, because the game is a 32-bit program.
            using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
            using (RegistryKey? key = hklm.OpenSubKey(@"SOFTWARE\Sims(Steam)\The Sims 3"))
            {
                string? dir = key?.GetValue("Install Dir") as string;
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
        static string? GetArg(string[] args, string name)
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