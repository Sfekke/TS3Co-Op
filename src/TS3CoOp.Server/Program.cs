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
            public string? ByeReason;       // what their bridge said just before closing ("closed the game"), null = it just went
            public DateTime CameAt = DateTime.UtcNow;   // when it connected. A launcher asks right away, so that's when it got in line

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

        // A new household on its way to the host (one at a time): who sent it, and since when. Null = none.
        static string? householdFrom;
        static DateTime householdSince;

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
                sessionBaseSave = Path.GetFileName(saveName);   // progress of the session goes back into this one at the end
                Console.WriteLine("Read " + Path.GetFileName(saveName) + " (" + saveZip.Length / 1024 + " KB zipped). Joining players still get a fresh save from the host's game.");
            }
            else
            {
                Console.WriteLine("Joining players get a fresh save from the host's game, once the host's bridge is connected with a world loaded.");
            }

            // The server window closed or Ctrl+C: also copy the session back (the host exiting ends the session in EndSession).
            AppDomain.CurrentDomain.ProcessExit += delegate { CopySessionBack("the server stopped"); };
            Console.CancelKeyPress += delegate { CopySessionBack("the server was stopped (Ctrl+C)"); };

            joinTimer = new Timer(_ => { lock (clientsLock) CheckJoinTimers(); }, null, 5000, 5000);   // timeouts for the join steps

            int port = Protocol.DefaultPort;
            // Listen on IPv6 and IPv4 at the same time.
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

                    // The host starting up: a launcher on this PC while no host is in game yet gets the --save world right away.
                    // That's the world the host is about to play, so it isn't stale for them.
                    bool hostStarting;
                    lock (clientsLock) hostStarting = client.IsLocal && FindHost() == null && saveZip != null;
                    if (hostStarting)
                    {
                        Console.WriteLine(client.Name + " is starting the host's game, sending the --save world.");
                        SendSave(client);
                        return;
                    }

                    // Everyone else: always in line for a FRESH save from the host's game. No host yet: it waits for one (see QueueForSave).
                    // Never the --save copy from when the server started: that's an old world, and the host would play on without them.
                    lock (clientsLock) QueueForSave(client);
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
                MemoryStream? household = null;   // a new household's file coming in from this player
                long householdSize = 0;
                string householdHeader = "";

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
                            bool firstState = !client.HasState;   // the first state from this bridge: its game has a world loaded and a clock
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
                            if (firstState && client.IsLocal) HostArrived();   // the host's game is in: launchers waiting for it get their turn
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
                    else if (type == MessageType.HouseholdBegin)
                    {
                        // A player made a new household: "size|lotId|funds|ext|name". Collect it here, then offer it to the host.
                        household = null;
                        string[] h = Encoding.UTF8.GetString(payload).Split('|', 5);
                        if (h.Length < 5 || !long.TryParse(h[0], out householdSize) || householdSize <= 0 || householdSize > Protocol.MaxHouseholdSize
                            || !ulong.TryParse(h[1], out ulong lotId) || !int.TryParse(h[2], out int funds)) continue;   // never trust what a client sends
                        string? busy;
                        lock (clientsLock)
                            busy = FindHost() == null ? "no host in game" : FindHost() == client ? "the host can add households itself"
                                : householdFrom != null ? householdFrom + "'s household is on its way first, try again in a minute"
                                : joinState != JoinState.Idle && joinState != JoinState.Held ? "a save is being sent, try again in a minute" : null;
                        if (busy != null) { SendControl(client, "HHFAIL|" + busy); continue; }
                        household = new MemoryStream((int)householdSize);
                        householdHeader = lotId + "|" + funds + "|" + HouseholdFile.SafeExtension(h[3]) + "|" + Clean(h[4], 40).Replace('|', ' ');
                    }
                    else if (type == MessageType.HouseholdChunk && household != null)
                    {
                        if (household.Length + payload.Length > householdSize) { household = null; SendControl(client, "HHFAIL|the file was bigger than announced"); continue; }
                        household.Write(payload, 0, payload.Length);
                    }
                    else if (type == MessageType.HouseholdEnd && household != null)
                    {
                        byte[] data = household.ToArray();
                        household = null;
                        if (data.Length != householdSize) { SendControl(client, "HHFAIL|the file arrived incomplete"); continue; }
                        lock (clientsLock) OfferHousehold(client, householdHeader, data);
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
                bool wasHost;
                lock (clientsLock)
                {
                    wasHost = clients.Contains(client) && FindHost() == client;
                    wasIn = clients.Remove(client);
                    bool wasWaiting = waiting.Remove(client);
                    if (wasIn && client.IsLocal && joinState != JoinState.Idle && !wasHost) CancelWaiting("the host left");
                    // A joiner that drops out must never leave everyone paused. Launchers close on purpose once they have the save,
                    // so only a game that was still loading counts there; anyone in line before the save went out counts always.
                    else if (!client.IsLauncher && pendingLoads.Remove(client.Name) && joinState == JoinState.Loading)
                    {
                        Tell(client.Name + " left while loading.");
                        if (pendingLoads.Count == 0) FinishLoading();
                    }
                    else if (wasWaiting && waiting.Count == 0 && (joinState == JoinState.Asking || joinState == JoinState.Saving))
                        CancelWaiting(client.Name + " left before getting the save");
                }
                client.Tcp.Close();
                string reason = client.ByeReason != null ? " (" + client.ByeReason + ")" : "";
                if (wasHost) EndSession(client.Name + " has disconnected" + reason + ", the session has ended.");   // never returns
                if (wasIn)
                {
                    Console.WriteLine(client.Name + " left" + reason);
                    Broadcast(client, client.Name + " has disconnected" + reason);
                    lock (clientsLock) { ChooseClock(); SendPlayers(); }   // if the clock left, someone else takes over. Their map tags go away
                }
            }
        }

        // The host left: the session is over. Every player gets END|text (their bridge shows it, their mod stops syncing, then their
        // bridge closes), waiting launchers get "no world", and the server stops. Later the GUI will own the server; for now it's the CLI.
        static string? sessionBaseSave;          // the --save the server was started with, e.g. "Bridgeport.sims3"
        static bool sessionCopiedBack = false;

        // Round 12b: a session is played on TS3CoOp_Session.sims3 (fresh saves arrive as TS3CoOp_Resync.sims3). At the end, the newest
        // of those goes back into the save the server was started with, so progress lands there. The original is kept as
        // <save>.bak (the first backup is never overwritten, later ones go to <save>.bak2). Runs once.
        static void CopySessionBack(string why)
        {
            lock (typeof(Program))
            {
                if (sessionCopiedBack || sessionBaseSave == null) return;
                sessionCopiedBack = true;
            }
            try
            {
                string saves = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Electronic Arts", "The Sims 3", "Saves");
                string target = Path.Combine(saves, sessionBaseSave);
                if (sessionBaseSave.StartsWith("TS3CoOp_", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Copy-back: the --save is a session save itself, nothing to copy."); return; }
                string? newest = null;
                foreach (string name in new string[] { "TS3CoOp_Session.sims3", "TS3CoOp_Resync.sims3" })
                {
                    string folder = Path.Combine(saves, name);
                    if (!Directory.Exists(folder)) continue;
                    if (newest == null || Directory.GetLastWriteTimeUtc(folder) > Directory.GetLastWriteTimeUtc(newest)) newest = folder;
                }
                if (newest == null) { Console.WriteLine("Copy-back: no session save found, " + sessionBaseSave + " left as it was."); return; }
                if (Directory.Exists(target))
                {
                    string bak = target + ".bak";
                    if (Directory.Exists(bak)) bak = target + ".bak2";
                    CopyFolder(target, bak);
                    Console.WriteLine("Copy-back: backup of " + sessionBaseSave + " -> " + Path.GetFileName(bak));
                }
                CopyFolder(newest, target);
                Console.WriteLine("Copy-back (" + why + "): " + Path.GetFileName(newest) + " -> " + sessionBaseSave + " done.");
            }
            catch (Exception e) { Console.WriteLine("Copy-back failed: " + e.Message + " (the session save is still in TS3CoOp_Session.sims3)"); }
        }

        // Makes "to" an exact copy of "from": old contents removed first, then every file and subfolder copied.
        static void CopyFolder(string from, string to)
        {
            if (Directory.Exists(to)) Directory.Delete(to, true);
            Directory.CreateDirectory(to);
            foreach (string dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
            foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), true);
        }

        static void EndSession(string text)
        {
            Console.WriteLine(text);
            Client[] players;
            lock (clientsLock)
            {
                RefuseLaunchers(text);
                players = clients.ToArray();
            }
            foreach (Client c in players) SendControl(c, "END|" + text);
            Thread.Sleep(1000);   // let the last line reach everyone before the connections close
            foreach (Client c in players)
                try { c.Tcp.Close(); } catch { }
            CopySessionBack("the session ended");
            Console.WriteLine("Server stopped.");
            Environment.Exit(0);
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

        // How long a launcher may wait for the host's game to connect, in seconds.
        const int kHostWaitSeconds = 300;

        // A launcher wants the world. It always waits in line for a fresh save from the host's game. The host is "in game" once its
        // bridge has sent a state, which the mod only writes with a world loaded: then there's a clock. Not there yet: the launcher
        // waits, HostArrived starts the round when the host shows up, and CheckJoinTimers says no after kHostWaitSeconds.
        static void QueueForSave(Client launcher)
        {
            waiting.Add(launcher);
            if (FindHost() == null)
            {
                Tell(launcher.Name + " wants to join. The host's game isn't connected yet (no host bridge with a world loaded), waiting for it, at most "
                    + kHostWaitSeconds / 60 + " minutes...");
                return;
            }
            Tell(launcher.Name + " wants to join, asking the host...");
            if (joinState == JoinState.Idle) NextRound(false);
            else if (joinState == JoinState.Held) NextRound(true);   // someone new: ask the host again, with the count
            // Asking, Saving or Loading: they're in line and get the next save (or this one, if the host hasn't saved yet)
        }

        // The host's bridge just sent its first state. Launchers that came too early are already in line: ask the host now.
        static void HostArrived()
        {
            bool launchers = false;
            foreach (Client c in waiting) if (c.IsLauncher) launchers = true;
            if (!launchers || joinState != JoinState.Idle) return;
            Tell("The host's game is in, asking the host...");
            NextRound(false);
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
            if (kind == "LOG") { Console.WriteLine("LOG " + client.Name + ": " + text.Substring(4)); return; }   // mod diagnostics
            if (kind != "ACTIVE" && kind != "S" && kind != "H" && kind != "R") Console.WriteLine("Control from " + client.Name + ": " + text);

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
                Tell(client.Name + " needs a fresh save, sending one.");   // drifted too far, or undoing a household the host couldn't add
                QueueResync(client);
            }
            else if (kind == "ACTIVE")
            {
                // "ACTIVE|id": which household this player's game has active. The host's one counts as taken for everyone else.
                if (ulong.TryParse(arg, out ulong active) && active != client.ActiveHousehold)
                {
                    client.ActiveHousehold = active;
                    if (client.IsLocal) SendPlayers();   // the host's household is what everyone tags as the host's home
                    else if (households.TryGetValue(client.Name, out string? claim) && claim.Split('|')[0] != active.ToString())
                    {
                        // "ACTIVE|id|name" from a client that switched households in its own game (Change Active Household, Edit Town).
                        // Same rules as CLAIM: free -> it's theirs now and everyone's tags/puppets follow; taken -> back to their own.
                        // No claim yet (still picking) -> nothing, the picker handles it. Converges: their switch back reports the claim.
                        string name = parts.Length >= 3 ? Clean(parts[2], 40) : active.ToString();
                        if (Array.IndexOf(UsedHouseholds(client), active) >= 0)
                        {
                            Client? host = FindHost();
                            // Right after a load every client's game has the host's household active for a moment: quiet then.
                            if (host == null || host.ActiveHousehold != active)
                                try { lock (client) Protocol.Write(client.Stream, MessageType.Chat, name + " is played by someone else, switching you back."); } catch { }
                            SendHousehold(client, claim);
                        }
                        else
                        {
                            households[client.Name] = active + "|" + name;
                            Tell(client.Name + " now plays " + name);
                            SendPlayers();
                        }
                    }
                }
            }
            else if ((kind == "S" || kind == "H" || kind == "R") && parts.Length >= 3
                && ulong.TryParse(arg, System.Globalization.NumberStyles.HexNumber, null, out ulong syncHousehold))
            {
                // Live world sync. "S|hh|..." state and "H|hh|..." fingerprints: only from the household's owner, to everyone else.
                // "R|hh|areas": someone's copy is off, to the owner only. hh in hex. The server doesn't look inside.
                Client? owner = FindOwner(syncHousehold);
                bool diag = parts.Length > 2 && (parts[2] == "O" || parts[2] == "I");
                if (diag) Console.WriteLine("ROUTE " + kind + "|" + parts[2] + " from " + client.Name + ": "
                    + (owner == null ? "no owner for household " + arg + ", dropped"
                       : "owner " + owner.Name + (kind == "R" ? ", to the owner" : owner == client ? ", forwarded" : ", dropped (not the owner)")));
                // Round 12c fix: the log line used to be an else-if branch, so O and I lines were logged as forwarded but never sent.
                if (owner == null) { }
                else if (kind == "R") { if (owner != client) SendControl(owner, text); }
                else if (owner == client)
                    foreach (Client c in clients) if (c != client && !c.IsLauncher) SendControl(c, text);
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
            else if (kind == "HHDONE" && client == FindHost() && parts.Length >= 4 && ulong.TryParse(parts[2], out ulong newId))
            {
                // "HHDONE|player|id|name": the host moved the new household in. It's theirs; a fresh save brings it to them.
                string player = Clean(parts[1], Protocol.MaxNameLength);
                string name = Clean(parts[3], 40);
                householdFrom = null;
                households[player] = newId + "|" + name;   // after loading, their mod gets HOUSEHOLD|id|name and switches to it
                Tell(player + "'s household " + name + " moved in. Sending everyone a fresh save...");
                Client? owner = FindPlayer(player);
                if (owner != null) QueueResync(owner);
                SendPlayers();
            }
            else if (kind == "HHFAIL" && client == FindHost() && parts.Length >= 3)
                HouseholdFailed(Clean(parts[1], Protocol.MaxNameLength), Clean(parts[2], 80));
            else if (kind == "BYE") client.ByeReason = Clean(arg, 40);   // the connection closes right after this
            else if (kind == "INVITE" && parts.Length >= 8 && ulong.TryParse(parts[3], out ulong toHousehold))
            {
                // "INVITE|kind|fromSim|toHousehold|toSim|lotId|fromName|toName": a player's Sim invites another player's Sim.
                // The Sim's owner gets "INVITE|inviter|kind|fromSim|toSim|lotId|fromName|toName" and answers Yes / No in game.
                string what = Clean(parts[1], 8);
                string fromSim = Clean(parts[2], 20), toSim = Clean(parts[4], 20), lot = Clean(parts[5], 20);
                string fromName = Clean(parts[6], 30), toName = Clean(parts[7], 30);
                Client? owner = FindOwner(toHousehold);
                if (owner == null || owner == client)
                    SendControl(client, "INVITEANS|gone|" + what + "|" + fromSim + "|" + toSim + "|" + toName + "|");
                else
                {
                    Console.WriteLine(client.Name + " invites " + toName + " (" + owner.Name + "): " + what);
                    SendControl(owner, "INVITE|" + client.Name.Replace('|', ' ') + "|" + what + "|" + fromSim + "|" + toSim + "|" + lot
                        + "|" + fromName + "|" + toName);
                }
            }
            else if (kind == "INVITEANS" && parts.Length >= 7)
            {
                // "INVITEANS|inviter|yes/no|kind|fromSim|toSim|toName" from the owner: back to the inviter, with who answered.
                Client? inviter = FindPlayer(Clean(parts[1], Protocol.MaxNameLength));
                string answer = parts[2] == "yes" ? "yes" : "no";
                if (inviter != null && inviter != client)
                    SendControl(inviter, "INVITEANS|" + answer + "|" + Clean(parts[3], 8) + "|" + Clean(parts[4], 20) + "|" + Clean(parts[5], 20)
                        + "|" + Clean(parts[6], 30) + "|" + client.Name.Replace('|', ' '));
            }
        }

        // The player who plays this household: a client's claim, or the host's active household. Never a waiting launcher.
        static Client? FindOwner(ulong householdId)
        {
            if (householdId == 0) return null;
            foreach (Client c in clients)
            {
                if (c.IsLauncher) continue;
                if (!c.IsLocal && households.TryGetValue(c.Name, out string? claim) && claim.Split('|')[0] == householdId.ToString()) return c;
            }
            foreach (Client c in clients)
                if (!c.IsLauncher && c.IsLocal && c.ActiveHousehold == householdId) return c;
            return null;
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

        // "HOUSEHOLD|id|name|used=a,b": the player's household ("|" alone = not chosen yet), and the ones that are taken.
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
                    catch (Exception e)
                    {
                        Console.WriteLine("Couldn't send the save to " + c.Name + ": " + e.Message);
                        lock (clientsLock)   // it will never load it: don't wait for it
                            if (pendingLoads.Remove(c.Name) && joinState == JoinState.Loading && pendingLoads.Count == 0)
                            { Tell("Couldn't send the save to " + c.Name + ", playing on."); FinishLoading(); }
                    }
                    if (c.IsLauncher) c.Tcp.Close();   // a launcher only wanted the world
                }
            }) { IsBackground = true }.Start();
        }

        // ---- New households. Everything here runs with clientsLock held. ----

        // A client's household file is complete: offer it to the host. The host's bridge stores it in the library, its mod asks.
        static void OfferHousehold(Client from, string header, byte[] data)
        {
            Client? host = FindHost();
            if (host == null) { SendControl(from, "HHFAIL|no host in game"); return; }
            if (householdFrom != null) { SendControl(from, "HHFAIL|" + householdFrom + "'s household is on its way first, try again in a minute"); return; }
            householdFrom = from.Name;
            householdSince = DateTime.UtcNow;
            string player = from.Name;
            Tell(player + " made a new household, " + header.Split('|')[3] + ". Asking the host...");
            new Thread(() =>   // a few MB: not while holding the lock
            {
                try { Protocol.WriteFile(host.Stream, host, MessageType.HouseholdBegin, MessageType.HouseholdChunk, MessageType.HouseholdEnd, player + "|" + header, data); }
                catch (Exception e) { lock (clientsLock) HouseholdFailed(player, "couldn't send it to the host: " + e.Message); }
            }) { IsBackground = true }.Start();
        }

        // The household wasn't added. Tell the player why; their mod lets them try again, or undo it with a fresh save.
        static void HouseholdFailed(string player, string why)
        {
            if (householdFrom == player) householdFrom = null;
            Tell(player + "'s new household wasn't added: " + why);
            Client? c = FindPlayer(player);
            if (c != null) SendControl(c, "HHFAIL|" + why);
        }

        static Client? FindPlayer(string name)
        {
            foreach (Client c in clients)
                if (c.Name == name && !c.IsLauncher) return c;
            return null;
        }

        // A fresh save for one player (drifted too far, or their world has to match the host's again), as soon as nothing else runs.
        static void QueueResync(Client c)
        {
            if (waiting.Contains(c)) return;
            waiting.Add(c);
            if (joinState == JoinState.Idle || joinState == JoinState.Held) NextRound(joinState == JoinState.Held);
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
                if (c.IsLauncher) RefuseLauncher(c, why);
        }

        // Tells one launcher "no", with the reason, and lets it go.
        static void RefuseLauncher(Client c, string why)
        {
            waiting.Remove(c);
            try { lock (c) { Protocol.Write(c.Stream, MessageType.Chat, why); Protocol.Write(c.Stream, MessageType.SaveBegin, "0"); } }
            catch { }
            c.Tcp.Close();
        }

        // Every 5 seconds: nobody may stay stuck in a step forever. Not even a household waiting for the host.
        static void CheckJoinTimers()
        {
            double seconds = (DateTime.UtcNow - joinStateSince).TotalSeconds;
            if (householdFrom != null && (DateTime.UtcNow - householdSince).TotalSeconds > 240)
                HouseholdFailed(householdFrom, "the host didn't answer within 4 minutes");
            if (joinState == JoinState.Asking && seconds > 180) { HoldAll(false); SetJoinState(JoinState.Held); Tell("The host didn't answer, playing on."); }
            else if (joinState == JoinState.Held && seconds > 120) NextRound(true);
            else if (joinState == JoinState.Saving && seconds > 120) CancelWaiting("the host didn't save in time");
            else if (joinState == JoinState.Loading && seconds > 240) { Tell("Still not loaded after 4 minutes, playing on without them."); FinishLoading(); }

            // Launchers waiting for a host that never came: a clear "no" after kHostWaitSeconds, each on its own clock.
            if (FindHost() == null)
                foreach (Client c in waiting.ToArray())
                    if (c.IsLauncher && (DateTime.UtcNow - c.CameAt).TotalSeconds > kHostWaitSeconds)
                        RefuseLauncher(c, "The host's game didn't connect within " + kHostWaitSeconds / 60
                            + " minutes. Ask the host to load the world and start their bridge, then try again.");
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
            try { SaveDiff.Measure(folder, Path.GetFileName(folder.TrimEnd('/', '\\'))); } catch { }   // measurement only: logs how much a diff would save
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