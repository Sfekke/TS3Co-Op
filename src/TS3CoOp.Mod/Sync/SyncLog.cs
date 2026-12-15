using System;
using System.Collections.Generic;

namespace TS3CoOp
{
    // Round 12b diagnostics: short "C|LOG|text" lines that the bridge logs ("To the server") and the server prints
    // ("LOG name: text"). Queued like everything else, so they never push a real line out. Off with kSyncLog = false.
    public partial class Instantiator
    {
        private const bool kSyncLog = true;
        private static List<string> sLogQueue = new List<string>();
        private static Dictionary<string, bool> sLoggedOnce = new Dictionary<string, bool>();

        private static void SyncLog(string text)
        {
            if (!kSyncLog) return;
            if (text.Length > 150) text = text.Substring(0, 150);
            if (sLogQueue.Count < 40) sLogQueue.Add("C|LOG|" + text.Replace('|', '/'));
        }

        // Errors: once per place, so a failing pump doesn't flood.
        private static void SyncLogError(string where, Exception ex)
        {
            if (sLoggedOnce.ContainsKey(where + ex.GetType().Name)) return;
            sLoggedOnce[where + ex.GetType().Name] = true;
            SyncLog("ERR " + where + ": " + ex.GetType().Name + " " + ex.Message);
        }

        private static void FlushSyncLog()
        {
            if (sLogQueue.Count == 0 || Mailbox.PendingCount > 2) return;
            Mailbox.QueueAction(sLogQueue[0]);
            sLogQueue.RemoveAt(0);
        }
    }
}
