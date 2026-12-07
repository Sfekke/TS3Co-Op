using System;
using System.Collections.Generic;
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

        static void Main(string[] args)
        {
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
                // The first message must be Hello with a name, otherwise we hang up.
                if (!Protocol.TryRead(client.Stream, out MessageType type, out string name) || type != MessageType.Hello)
                    return;

                client.Name = Clean(name, Protocol.MaxNameLength);
                if (client.Name.Length == 0) return;

                lock (clientsLock) clients.Add(client);
                Console.WriteLine(client.Name + " joined from " + from);
                Broadcast(client, client.Name + " joined");

                while (Protocol.TryRead(client.Stream, out type, out string text))
                {
                    if (type != MessageType.Chat) continue;   // ignore anything we don't know
                    string line = client.Name + ": " + Clean(text, Protocol.MaxChatLength);
                    Console.WriteLine(line);
                    Broadcast(client, line);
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
    }
}