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
            public bool IsLocal;   // connected from this PC, so it's the host's own bridge
            public bool IsLauncher;   // a launcher waiting for the world, not a player in game
            public ulong ActiveHousehold;   // the household this player's game has active right now (their mod reports it), 0 = not known

            // This player's latest game state, for choosing the clock.
            public bool HasState;
            public long Ticks;
            public int Speed;
            public bool Away;              // away (build/buy, CAS, a menu) for more than a second
            public DateTime? AwaySince;    // when the Away flag first showed up
            public DateTime? InStepSince;  // host only: since when its time matches the clock's
        }

        static readonly List<Client> clients = new List<Client>();
        static readonly object clientsLock = new object();   // players join and leave from different threads

        // The clock (time authority): the player whose time everyone else follows. Null = nobody, time stands still.
        static Client? clock;
        const int FlagAway = 16;   // same as in the mod's Mailbox.cs

        static byte[]? saveZip;   // the host's save, zipped, ready to send to whoever asks

        // Save transfer: a player joins, or a client drifted too far. One at a time, never two saves at once.
        // Idle -> Asking (the host's dialog) -> Saving (the host saves) -> Loading (everyone else loads) -> Idle.
        // Held = the host said "wait for more players": we play on and ask again when someone new comes, or after 2 minutes.
        enum JoinState { Idle, Asking, Held, Saving, Loading }
        static JoinState joinState = JoinState.Idle;
        static DateTime joinStateSince = DateTime.UtcNow;
        static readonly List<Client> waiting = new List<Client>();        // launchers that want the world, and players who asked for a resync
        static readonly HashSet<string> pendingLoads = new HashSet<string>();   // who still has to report "loaded"
        static readonly Dictionary<string, string> households = new Dictionary<string, string>();   // player name -> "id|name" of the household they claimed in game (this session)
        static Timer? joinTimer;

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

            joinTimer = new Timer(_ => { lock (clientsLock) CheckJoinTimers(); }, null, 5000, 5000);   // timeouts for the join steps

            int port = Protocol.DefaultPort;            // Listen on IPv6 and IPv4 at the same time.
            TcpListener listener = new TcpListener(IPAddress.IPv6Any, port);
            listener.Server.DualMode = true;
            listener.Start();
            Console.WriteLine("TS3CoOp server listening on port " + port);

            while (true)
            {
                TcpClient tcp = listener.AcceptTcpClient();   // waits until someone connects
                tcp.NoDelay = true;   // send small messages right away. Without this, Windows may hold a state back for up to 200 ms
                Client client = new Client { Tcp = tcp, Stream = tcp.GetStream() };
                new Thread(() => Serve(client)) { IsBackground = true }.Start();
            }
        }

        // Runs on its own thread for each connected player.
        static void Serve(Client client)
        {
            IPEndPoint? endPoint = client.Tcp.Client.RemoteEndPoint as IPEndPoint;
            string from = endPoint?.ToString() ?? "?";
            // For now the host plays on the PC that runs the server, so only a bridge on this PC may send the game state.
            if (endPoint != null)
            {
                // Because of DualMode, IPv4 addresses arrive dressed up as IPv6 (::ffff:127.0.0.1), so unwrap them first.
                IPAddress address = endPoint.Address.IsIPv4MappedToIPv6 ? endPoint.Address.MapToIPv4() : endPoint.Address;
                client.IsLocal = IPAddress.IsLoopback(address);
            }
            try
            {
                if (!Protocol.TryRead(client.Stream, out MessageType type, out string name)) return;

                // A launcher that only wants the world: send it and hang up, without announcing anyone.
                // The launcher sends the player's name. It waits in line for a fresh save from the host.
                if (type == MessageType.SaveRequest)
                {
                    client.IsLauncher = true;
                    string player = Clean(name, Protocol.MaxNameLength);
                    client.Name = player.Length > 0 ? player : "launcher at " + from;

                    bool queued;
                    lock (clientsLock) queued = QueueForSave(client);
                    if (!queued) { SendSave(client); return; }   // no host in game: the old way, the --save zip
                    while (Protocol.TryRead(client.Stream, out type, out byte[] _)) { }   // wait until we hang up after sending, or it gives up
                    return;
                }

                // Everyone else has to start with Hello and a name, otherwise we hang up.
                if (type != MessageType.Hello) return;

                client.Name = Clean(name, Protocol.MaxNameLength);
                if (client.Name.Length == 0) return;   // an empty name after cleaning means junk, so hang up

                lock (clientsLock) clients.Add(client);
                Console.WriteLine(client.Name + " joined from " + from);
                Broadcast(client, client.Name + " joined");
                lock (clientsLock) TellClock(client);   // so the newcomer knows whom to follow

                while (Protocol.TryRead(client.Stream, out type, out byte[] payload))
                {
                    if (type == MessageType.Chat)
                    {
                        string line = client.Name + ": " + Clean(Encoding.UTF8.GetString(payload), Protocol.MaxChatLength);
                        Console.WriteLine(line);
                        Broadcast(client, line);
                    }
                    else if (type == MessageType.SaveRequest)
                    {
                        SendSave(client);
                    }
                    else if (type == MessageType.State)
                    {
                        // Everyone sends their state. We remember it, pick the clock, and pass on only the clock's state.
                        if (!Protocol.TryParseState(payload, out long ticks, out int speed, out int flags)) continue;
                        bool isClock;
                        lock (clientsLock)
                        {
                            DateTime now = DateTime.UtcNow;
                            client.HasState = true;
                            client.Ticks = ticks;
                            client.Speed = speed;
                            // A menu or a quick outfit change shouldn't move the clock around, so only count away after a second.
                            if ((flags & FlagAway) == 0) { client.AwaySince = null; client.Away = false; }
                            else
                            {
                                if (client.AwaySince == null) client.AwaySince = now;
                                client.Away = (now - client.AwaySince.Value).TotalSeconds > 1.0;
                            }
                            ChooseClock();
                            isClock = client == clock;
                        }
                        if (isClock) Relay(client, MessageType.State, payload);
                    }
                    else if (type == MessageType.Control)
                    {
                        lock (clientsLock) HandleControl(client, Encoding.ASCII.GetString(payload, 0, Math.Min(payload.Length, 200)));
                    }
                    else if (type == MessageType.Action)
                    {
                        // Host and clients both send these. Pass them on untouched; the receiving mod checks what's inside.
                        if (payload.Length > 0 && payload.Length <= Protocol.MaxActionLength)
                            Relay(client, MessageType.Action, payload);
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
                lock (clientsLock)
                {
                    wasIn = clients.Remove(client);
                    waiting.Remove(client);
                    if (wasIn && client.IsLocal && joinState != JoinState.Idle) CancelWaiting("the host left");
                }
                client.Tcp.Close();
                if (wasIn)
                {
                    Console.WriteLine(client.Name + " left");
                    Broadcast(client, client.Name + " left");
                    lock (clientsLock) { ChooseClock(); SendPlayers(); }   // if the clock left, someone else takes over. Their map tags go away
                }
            }
        }

        // Picks the clock. Call with clientsLock held. In order:
        // 1. the host, if it isn't away and (it's the clock already, there is no clock, or its time has matched the clock's for a second);
        // 2. otherwise the current clock, as long as it's still here and not away;
        // 3. otherwise the first other player who isn't away, and the host (even if not in step yet) as a last resort;
        // 4. nobody: everyone is away, so time simply stands still.
        static void ChooseClock()
        {
            Client? host = null;
            foreach (Client c in clients)
                if (c.IsLocal && c.HasState) { host = c; break; }
            Client? current = clock != null && clients.Contains(clock) && !clock.Away ? clock : null;

            Client? next = null;
            if (host != null && !host.Away && (current == null || current == host || HostInStep(host, current))) next = host;
            else if (current != null) next = current;
            else
            {
                foreach (Client c in clients)
                    if (c != host && c.HasState && !c.Away) { next = c; break; }
                if (next == null && host != null && !host.Away) next = host;
            }

            if (next == clock) return;
            clock = next;
            Console.WriteLine("Clock: " + (clock == null ? "nobody (everyone is away, time stands still)" : clock.Name));
            foreach (Client c in clients) TellClock(c);
        }

        // Is the host's time close enough to the clock's to hand the clock back without a jump? Same tolerance as the mod,
        // and it has to hold for a whole second, so one lucky moment doesn't count.
        static bool HostInStep(Client host, Client current)
        {
            double minutes = Math.Abs(host.Ticks - current.Ticks) / 37.5;   // 37.5 ticks per sim minute
            double rate = current.Speed == 2 ? 3 : current.Speed >= 3 ? 10 : 1;
            double tolerance = current.Speed == 0 ? 0.2 : 0.5 + 0.15 * rate;
            if (minutes > tolerance) { host.InStepSince = null; return false; }
            if (host.InStepSince == null) host.InStepSince = DateTime.UtcNow;
            return (DateTime.UtcNow - host.InStepSince.Value).TotalSeconds >= 1.0;
        }

        // Tells one player who the clock is.
        static void TellClock(Client c)
        {
            try { lock (c) Protocol.WriteAuthority(c.Stream, clock == null ? "" : clock.Name, c == clock); }
            catch { /* that player is gone, their own thread cleans up */ }
        }

        // Sends the zipped save in pieces: SaveBegin (size), SaveChunk, SaveChunk, ..., SaveEnd.
        static void SendSave(Client client) { SendSave(client, saveZip); }

        static void SendSave(Client client, byte[]? zip)
        {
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

        // ---- Save transfer. Everything below runs with clientsLock held. ----

        static Client? FindHost()
        {
            foreach (Client c in clients)
                if (c.IsLocal && c.HasState) return c;
            return null;
        }

        static void SetJoinState(JoinState state)
        {
            joinState = state;
            joinStateSince = DateTime.UtcNow;
            Console.WriteLine("Join: " + state);
        }

        // A launcher wants the world. False = no host in game, so the caller sends the old --save zip instead.
        static bool QueueForSave(Client launcher)
        {
            if (FindHost() == null) return false;
            waiting.Add(launcher);
            Tell(launcher.Name + " wants to join, asking the host...");
            if (joinState == JoinState.Idle) NextRound(false);
            else if (joinState == JoinState.Held) NextRound(true);   // someone new: ask the host again, with the count
            // Asking, Saving or Loading: they're in line and get the next save (or this one, if the host hasn't saved yet)
            return true;
        }

        // Starts the next round for whoever is waiting: pause everyone, then ask the host (joins) or save right away (resync only).
        static void NextRound(bool again)
        {
            if (waiting.Count == 0) { SetJoinState(JoinState.Idle); return; }
            Client? host = FindHost();
            if (host == null) { CancelWaiting("no host in game"); return; }

            HoldAll(true);
            List<string> joiners = new List<string>();
            foreach (Client c in waiting) if (c.IsLauncher) joiners.Add(c.Name);
            if (joiners.Count == 0) { StartSave(); return; }

            SetJoinState(JoinState.Asking);
            string names = string.Join(", ", joiners);
            if (names.Length > 120) names = names.Substring(0, 120) + "...";
            SendControl(host, "ASK|" + joiners.Count + "|" + names + "|" + (again ? "1" : "0"));
        }

        static void StartSave()
        {
            SetJoinState(JoinState.Saving);
            Tell("Saving the game for the other players, hold on...");
            Client? host = FindHost();
            if (host == null) { CancelWaiting("no host in game"); return; }
            SendControl(host, "SAVE");
        }

        static void HandleControl(Client client, string text)
        {
            string[] parts = text.Split('|');
            string kind = parts[0];
            string arg = parts.Length > 1 ? parts[1] : "";
            if (kind != "ACTIVE") Console.WriteLine("Control from " + client.Name + ": " + text);

            if (kind == "JOIN" && client.IsLocal && joinState == JoinState.Asking)
            {
                if (arg == "yes") StartSave();
                else if (arg == "wait") { HoldAll(false); SetJoinState(JoinState.Held); Tell("The host wants to wait for more players."); }
                else
                {
                    RefuseLaunchers("The host said no.");
                    if (waiting.Count > 0) StartSave();   // a resync still needs the save
                    else { HoldAll(false); SetJoinState(JoinState.Idle); }
                }
            }
            else if (kind == "SAVED" && client.IsLocal && joinState == JoinState.Saving) SendFreshSave(arg);
            else if (kind == "SAVEFAIL" && client.IsLocal && joinState == JoinState.Saving) CancelWaiting("the host couldn't save (" + arg + ")");
            else if (kind == "RESYNC" && !client.IsLocal && !waiting.Contains(client))
            {
                waiting.Add(client);
                Tell(client.Name + " drifted too far, sending a fresh save.");
                if (joinState == JoinState.Idle || joinState == JoinState.Held) NextRound(joinState == JoinState.Held);
            }
            else if (kind == "ACTIVE")
            {
                // "ACTIVE|id": which household this player's game has active. The host's one counts as taken for everyone else.
                if (ulong.TryParse(arg, out ulong active) && active != client.ActiveHousehold)
                {
                    client.ActiveHousehold = active;
                    if (client.IsLocal) SendPlayers();   // the host's household is what everyone tags as the host's home
                }
            }
            else if (kind == "CLAIM" && !client.IsLocal && parts.Length >= 3 && ulong.TryParse(parts[1], out ulong id))
            {
                // The player picked a household in game: "CLAIM|id|name". Taken by someone else: say so, and let them pick again.
                string name = Clean(parts[2], 40);
                if (Array.IndexOf(UsedHouseholds(client), id) >= 0)
                {
                    try { lock (client) Protocol.Write(client.Stream, MessageType.Chat, name + " is already played by someone else, pick another."); } catch { }
                    SendHousehold(client, "");
                }
                else
                {
                    households[client.Name] = id + "|" + name;
                    Tell(client.Name + " plays " + name);
                    SendHousehold(client, households[client.Name]);   // the go-ahead: their mod switches to it now
                    SendPlayers();
                }
            }
            else if (kind == "LOADED")
            {
                // Which household this player plays. Known: their mod makes it active (on every load, so a resync keeps it).
                // Not known yet: empty, and their mod asks them in game. The host plays the save's own household.
                if (!client.IsLocal) SendHousehold(client, households.TryGetValue(client.Name, out string? household) ? household : "");
                SendPlayers();   // a fresh world on their side: they need the list again (and it costs the others nothing)
                if (pendingLoads.Remove(client.Name) && joinState == JoinState.Loading && pendingLoads.Count == 0) FinishLoading();
            }
        }

        // "PLAYERS|name=householdId,...": who plays which household, for the map tags. The host: its active household.
        // A client: the household it claimed (a client that hasn't claimed one yet shares, so it gets no tag of its own).
        static void SendPlayers()
        {
            string list = "";
            foreach (Client c in clients)
            {
                ulong id = c.IsLocal ? c.ActiveHousehold : 0;
                if (!c.IsLocal && households.TryGetValue(c.Name, out string? claim)) ulong.TryParse(claim.Split('|')[0], out id);
                if (id == 0) continue;
                string entry = c.Name.Replace(',', ' ').Replace('=', ' ').Replace('|', ' ') + "=" + id;
                if (list.Length + entry.Length + 9 > 195) break;   // stay inside the mailbox's 200 characters
                list += (list.Length > 0 ? "," : "") + entry;
            }
            foreach (Client c in clients) SendControl(c, "PLAYERS|" + list);
        }

        // "HOUSEHOLD|id|name|used=a,b": the player's household
        static void SendHousehold(Client c, string household)
        {
            ulong[] used = UsedHouseholds(c);
            string list = "";
            for (int i = 0; i < used.Length && i < 7; i++) list += (i > 0 ? "," : "") + used[i];   // 7 Ids keep it inside the mailbox's 200 characters
            SendControl(c, "HOUSEHOLD|" + (household.Length > 0 ? household : "|") + "|used=" + list);
        }

        // Taken for this player: what the others have active right now, and what the others claimed.
        static ulong[] UsedHouseholds(Client except)
        {
            List<ulong> used = new List<ulong>();
            foreach (Client c in clients)
                if (c != except && c.ActiveHousehold != 0 && !used.Contains(c.ActiveHousehold)) used.Add(c.ActiveHousehold);
            foreach (KeyValuePair<string, string> claim in households)
                if (claim.Key != except.Name && ulong.TryParse(claim.Value.Split('|')[0], out ulong id) && !used.Contains(id)) used.Add(id);
            return used.ToArray();
        }

        // The host saved: zip it and send the very same save to everyone in line.
        static void SendFreshSave(string file)
        {
            file = Path.GetFileName(file);   // only a name, never a path
            string folder = Path.Combine(SaveFolder.SavesPath(), file);
            if (!file.EndsWith(".sims3", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(folder)) { CancelWaiting("can't find the save " + file); return; }

            Client[] receivers = waiting.ToArray();
            waiting.Clear();
            pendingLoads.Clear();
            foreach (Client c in receivers) pendingLoads.Add(c.Name);
            SetJoinState(JoinState.Loading);
            Tell("Sending the save, everyone stays paused until it's loaded.");

            new Thread(() =>
            {
                byte[] zip;
                try { zip = ZipSave(folder); }
                catch (Exception e) { lock (clientsLock) CancelWaiting("couldn't zip the save: " + e.Message); return; }
                saveZip = zip;   // the newest save, also for the old way
                foreach (Client c in receivers)
                {
                    try { SendSave(c, zip); }
                    catch (Exception e) { Console.WriteLine("Couldn't send the save to " + c.Name + ": " + e.Message); }
                    if (c.IsLauncher) c.Tcp.Close();   // a launcher only wanted the world
                }
            })
            { IsBackground = true }.Start();
        }

        static void FinishLoading()
        {
            pendingLoads.Clear();
            HoldAll(false);
            SetJoinState(JoinState.Idle);
            Tell("Everyone's in, play on!");
            if (waiting.Count > 0) NextRound(false);   // more came in while we were busy
        }

        static void CancelWaiting(string why)
        {
            Tell("Join cancelled: " + why);
            RefuseLaunchers("Join cancelled: " + why);
            waiting.Clear();
            pendingLoads.Clear();
            HoldAll(false);
            SetJoinState(JoinState.Idle);
        }

        // Tells every waiting launcher "no" (size 0 = no world) and lets it go.
        static void RefuseLaunchers(string why)
        {
            foreach (Client c in waiting.ToArray())
            {
                if (!c.IsLauncher) continue;
                waiting.Remove(c);
                try { lock (c) { Protocol.Write(c.Stream, MessageType.Chat, why); Protocol.Write(c.Stream, MessageType.SaveBegin, "0"); } }
                catch { }
                c.Tcp.Close();
            }
        }

        // Every 5 seconds: nobody may stay stuck in a step forever.
        static void CheckJoinTimers()
        {
            double seconds = (DateTime.UtcNow - joinStateSince).TotalSeconds;
            if (joinState == JoinState.Asking && seconds > 180) { HoldAll(false); SetJoinState(JoinState.Held); Tell("The host didn't answer, playing on."); }
            else if (joinState == JoinState.Held && seconds > 120) NextRound(true);
            else if (joinState == JoinState.Saving && seconds > 120) CancelWaiting("the host didn't save in time");
            else if (joinState == JoinState.Loading && seconds > 300) { Tell("Still not loaded after 5 minutes, playing on without them."); FinishLoading(); }
        }

        static void HoldAll(bool on)
        {
            foreach (Client c in clients) SendControl(c, "HOLD|" + (on ? "1" : "0"));
        }

        static void SendControl(Client c, string text)
        {
            try { lock (c) Protocol.Write(c.Stream, MessageType.Control, text); }
            catch { /* that player is gone, their own thread cleans up */ }
        }

        // A short line for everyone: the players see it as chat, waiting launchers print it.
        static void Tell(string text)
        {
            Console.WriteLine(text);
            foreach (Client c in clients)
                try { lock (c) Protocol.Write(c.Stream, MessageType.Chat, text); } catch { }
            foreach (Client c in waiting)
                if (c.IsLauncher) try { lock (c) Protocol.Write(c.Stream, MessageType.Chat, text); } catch { }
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

        // Passes a message on to everyone except the sender, exactly as it came in.
        static void Relay(Client sender, MessageType type, byte[] payload)
        {
            Client[] targets;
            lock (clientsLock) targets = clients.ToArray();
            foreach (Client c in targets)
            {
                if (c == sender) continue;
                try { lock (c) Protocol.Write(c.Stream, type, payload, payload.Length); }
                catch { /* that player is gone, their own thread cleans up */ }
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