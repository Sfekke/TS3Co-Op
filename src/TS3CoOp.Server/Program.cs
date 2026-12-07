using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TS3CoOp.Net;

namespace TS3CoOp.Server
{
    internal class Program
    {
        class Client
        {
            public TcpClient Tcp = null!;
            public NetworkStream Stream = null!;
            public string Name = "?";
        }

        static readonly List<Client> clients = new List<Client>();
        static readonly object clientsLock = new object();   // players join and leave from different threads

        static byte[]? saveZip;   // the host's save, zipped, ready to send to whoever asks

        static void Main(string[] args)
        {
            string? saveName = GetArg(args, "--save");
            if (saveName != null)
            {
                string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Electronic Arts", "The Sims 3", "Saves");
                string folder = Path.Combine(saves, Path.GetFileName(saveName));   // GetFileName: only a name, never a path
                if (!Directory.Exists(folder)) { Console.WriteLine("Save not found: " + folder); return; }

                saveZip = ZipSave(folder);
                Console.WriteLine("Hosting " + Path.GetFileName(saveName) + " (" + saveZip.Length / 1024 + " KB zipped)");
            }
            else
            {
                Console.WriteLine("No --save given, so clients can chat but can't download a world.");
            }

            int port = Protocol.DefaultPort;
            // Listen on IPv6 and IPv4 at the same time.
            TcpListener listener = new TcpListener(IPAddress.IPv6Any, port);
            listener.Server.DualMode = true;
            listener.Start();
            Console.WriteLine("TS3CoOp server listening on port " + port);

            while (true)
            {
                TcpClient tcp = listener.AcceptTcpClient();   // waits until someone connects
                Client client = new Client { Tcp = tcp, Stream = tcp.GetStream() };
                new Thread(() => Serve(client)) { IsBackground = true }.Start();
            }
        }

        // Runs on its own thread for each connected player.
        static void Serve(Client client)
        {
            string from = client.Tcp.Client.RemoteEndPoint?.ToString() ?? "?";
            try
            {
                if (!Protocol.TryRead(client.Stream, out MessageType type, out string name)) return;

                // A launcher that only wants the world: send it and hang up, without announcing anyone.
                if (type == MessageType.SaveRequest)
                {
                    client.Name = "launcher at " + from;
                    SendSave(client);
                    return;
                }

                // Everyone else has to start with Hello and a name, otherwise we hang up.
                if (type != MessageType.Hello) return;

                lock (clientsLock) clients.Add(client);
                Console.WriteLine(client.Name + " joined from " + from);
                Broadcast(client, client.Name + " joined");

                while (Protocol.TryRead(client.Stream, out type, out string text))
                {
                    if (type == MessageType.Chat)
                    {
                        string line = client.Name + ": " + Clean(text, Protocol.MaxChatLength);
                        Console.WriteLine(line);
                        Broadcast(client, line);
                    }
                    else if (type == MessageType.SaveRequest)
                    {
                        SendSave(client);
                    }
                    // anything we don't know gets ignored
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("Dropped " + from + ": " + e.Message);
            }
            finally
            {
                bool wasIn;
                lock (clientsLock) wasIn = clients.Remove(client);
                client.Tcp.Close();
                if (wasIn)
                {
                    Console.WriteLine(client.Name + " left");
                    Broadcast(client, client.Name + " left");
                }
            }
        }

        // Sends the zipped save in pieces: SaveBegin (size), SaveChunk, SaveChunk, ..., SaveEnd.
        static void SendSave(Client client)
        {
            byte[]? zip = saveZip;
            if (zip == null)
            {
                lock (client) Protocol.Write(client.Stream, MessageType.SaveBegin, "0");   // nothing to send
                return;
            }

            Console.WriteLine("Sending the save to " + client.Name + "...");
            lock (client) Protocol.Write(client.Stream, MessageType.SaveBegin, zip.Length.ToString());

            byte[] chunk = new byte[Protocol.ChunkSize];
            for (int at = 0; at < zip.Length; at += Protocol.ChunkSize)
            {
                int count = Math.Min(Protocol.ChunkSize, zip.Length - at);
                Array.Copy(zip, at, chunk, 0, count);
                // Lock per piece, so a chat line can slip in between. Every message has its own frame, so that's fine.
                lock (client) Protocol.Write(client.Stream, MessageType.SaveChunk, chunk, count);
            }

            lock (client) Protocol.Write(client.Stream, MessageType.SaveEnd, "");
            Console.WriteLine("Save sent to " + client.Name);
        }

        // Zips a save folder (a .sims3 save is a folder) into memory, keeping its subfolders.
        static byte[] ZipSave(string folder)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                    {
                        string entryName = Path.GetRelativePath(folder, file).Replace('\\', '/');
                        zip.CreateEntryFromFile(file, entryName);
                    }
                }
                return ms.ToArray();
            }
        }

        // Sends a chat line to everyone except the sender.
        static void Broadcast(Client sender, string text)
        {
            Client[] targets;
            lock (clientsLock) targets = clients.ToArray();
            foreach (Client c in targets)
            {
                if (c == sender) continue;
                try { lock (c) Protocol.Write(c.Stream, MessageType.Chat, text); }
                catch { /* that player is gone, their own thread cleans up */ }
            }
        }

        // Strips control characters and cuts to a maximum length: never trust what a client sends.
        static string Clean(string text, int max)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char ch in text)
                if (!char.IsControl(ch)) sb.Append(ch);
            string s = sb.ToString().Trim();
            return s.Length > max ? s.Substring(0, max) : s;
        }

        // Finds "--name value" in the arguments, or null if it isn't there.
        static string? GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }
    }
}