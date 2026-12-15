using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // Host: save quietly under the current name, then tell the server which folder to send. Retries a few times if the game says "not now".
        private static void SaveForJoin()
        {
            string why = null;
            try
            {
                Sims3.UI.IOptionsModel options = Sims3.UI.Responder.Instance.OptionsModel;
                why = SaveBlocker(options);
                if (why == null)
                {
                    if (options.SaveName == null || options.SaveName.Length == 0) options.SaveName = GameStates.LoadFileName;
                    if (options.SaveGame(true, true, false))   // synchronous, under SaveName, no "save as" dialog
                    {
                        sSavePending = false;
                        Mailbox.QueueAction("C|SAVED|" + options.SaveName);
                        return;
                    }
                    why = "the game didn't save";
                }
            }
            catch (Exception ex) { why = ex.GetType().Name; }
            finally { sSaveRunning = false; }

            sSaveTries++;
            if (sSaveTries < kMaxSaveTries) { sSaveRetryAt = DateTime.Now.AddSeconds(5); return; }
            sSavePending = false;
            Mailbox.QueueAction("C|SAVEFAIL|" + why);
            Notify("Couldn't save for the other players: " + why);
        }

        // In a session the save must keep its name: an empty OptionsModel.SaveName makes SaveGame ask for one
        // (OptionsModel.SaveGameSynchronous: StringInputDialog "NewTownTitle"), e.g. on a client after a fresh save was loaded.
        // With a name set, every save (ours, the game's "Save and continue") goes quietly under it.
        private static void EnsureSaveName()
        {
            Sims3.UI.IOptionsModel options = Sims3.UI.Responder.Instance != null ? Sims3.UI.Responder.Instance.OptionsModel : null;
            if (options == null || (options.SaveName != null && options.SaveName.Length > 0)) return;
            string name = GameStates.LoadFileName;
            if (name == null || name.Length == 0) name = "TS3CoOp_Session.sims3";
            options.SaveName = name.Substring(Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/')) + 1);   // a name, never a path
        }

        // Why we can't save right now, or null if we can.
        private static string SaveBlocker(Sims3.UI.IOptionsModel options)
        {
            if (options == null) return "no options model";
            if (!GameStates.IsInWorld()) return "not in a world";
            if (GameStates.HasTravelData) return "on vacation";
            if (Sims3.SimIFace.Gameflow.SaveIsDisabled) return "saving is off right now";
            if (options.SaveGameInProgress) return "already saving";
            if (!GameStates.IsLiveState) return "not in live mode";
            if (Sims3.UI.UIManager.GetModalWindow() != null) return "a dialog is open";
            if (Sims3.UI.ScreenGrabController.InProgress) return "taking a picture";
            if (!options.CanSaveGame()) return "the game says not now";
            return null;
        }

        // ---- The game's own "Do you wish to save before continuing?" (round 9) ----
        // InWorldState.PromptedSave (internal) asks Save and continue / Just continue / Cancel whenever Edit Town is entered from live
        // mode (the game's own Edit Town button), left again (Return to game, Change Active Household, which leaves through
        // ExitEditTown) or the game goes back to live mode. It's a plain ThreeButtonDialog (children: 1 text, 2/3/4 buttons) inside
        // a blocking Show(), so we can't replace the call, but in a session we can reshape the dialog once it's on screen:
        // "Just continue" (button 3) is hidden and the others read Save / Back. Save = the game's own SaveGame(true) and its own
        // way on; Back/Esc = Cancel = stay. Only that exact question (matched by its text), only in a co-op session.
        private static Sims3.UI.WindowBase sFixedSaveDialog = null;

        // Clicks a dialog button from code: the button's Click handlers live in UIManager.mEventRegistry[WinHandle]
        // (kEventButtonClick = 678582774); the handler's Target is the dialog. ThreeButtonDialog.OnButtonClick does
        // mResult = ...; EndDialog(id), so we do the same. All by name: these members aren't public in the real UI.dll.
        // WinHandle isn't public in the real UI.dll, so read it by name: the property first, then the backing field.
        private static object GetWinHandle(Sims3.UI.WindowBase win)
        {
            System.Reflection.BindingFlags inst = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            System.Reflection.PropertyInfo prop = typeof(Sims3.UI.WindowBase).GetProperty("WinHandle", inst);
            if (prop != null) return prop.GetValue(win, null);
            System.Reflection.FieldInfo field = typeof(Sims3.UI.WindowBase).GetField("mWinHandle", inst);
            return field != null ? field.GetValue(win) : null;
        }

        private static bool PressDialogButton(Sims3.UI.Button button)
        {
            try
            {
                System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                System.Reflection.FieldInfo regField = typeof(Sims3.UI.UIManager).GetField("mEventRegistry", any | System.Reflection.BindingFlags.Static);
                System.Collections.IDictionary registry = regField != null ? regField.GetValue(null) as System.Collections.IDictionary : null;
                if (registry == null) return false;
                object handle = GetWinHandle(button);
                if (handle == null || !registry.Contains(handle)) return false;
                object data = registry[handle];
                System.Reflection.FieldInfo typesField = data.GetType().GetField("EventTypesAndCallbacks", any | System.Reflection.BindingFlags.Instance);
                System.Collections.IDictionary types = typesField != null ? typesField.GetValue(data) as System.Collections.IDictionary : null;
                if (types == null || !types.Contains(678582774u)) return false;
                object glue = types[678582774u];
                System.Collections.IEnumerable handlers = null;
                for (Type t = glue.GetType(); t != null && handlers == null; t = t.BaseType)
                {
                    System.Reflection.FieldInfo f = t.GetField("mEventHandlers", any | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                    if (f != null) handlers = f.GetValue(glue) as System.Collections.IEnumerable;
                }
                if (handlers == null) return false;
                foreach (object h in handlers)
                {
                    Delegate d = h as Delegate;
                    ThreeButtonDialog dialog = d != null ? d.Target as ThreeButtonDialog : null;
                    if (dialog == null) continue;
                    System.Reflection.FieldInfo result = null;
                    for (Type t = dialog.GetType(); t != null && result == null; t = t.BaseType)
                        result = t.GetField("mResult", any | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                    System.Reflection.MethodInfo end = null;
                    for (Type t = dialog.GetType(); t != null && end == null; t = t.BaseType)
                        end = t.GetMethod("EndDialog", any | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly, null, new Type[] { typeof(uint) }, null);
                    if (result == null || end == null) return false;
                    result.SetValue(dialog, ThreeButtonDialog.ButtonPressed.SecondButton);
                    end.Invoke(dialog, new object[] { 3u });
                    return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        private static void FixSavePrompt()
        {
            Sims3.UI.WindowBase modal = Sims3.UI.UIManager.GetModalWindow();
            if (modal == null) { sFixedSaveDialog = null; return; }
            if (modal == sFixedSaveDialog) return;   // already done for this one
            Sims3.UI.Text text = modal.GetChildByID(1u, false) as Sims3.UI.Text;
            Sims3.UI.Button first = modal.GetChildByID(2u, false) as Sims3.UI.Button;
            Sims3.UI.Button second = modal.GetChildByID(3u, false) as Sims3.UI.Button;
            Sims3.UI.Button third = modal.GetChildByID(4u, false) as Sims3.UI.Button;
            if (text == null || first == null || second == null || third == null) return;
            string prompt = Localization.LocalizeString("Ui/Caption/PromptedSave:PromptEditTown");
            if (prompt == null || prompt.Length == 0 || text.Caption != prompt) return;
            sFixedSaveDialog = modal;
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.EditTownState))
            {
                // Going INTO Edit Town (the game's own button, from live mode): no question at all, we press "Just continue".
                // Leaving Edit Town (the only other place this caption shows) keeps Save / Back below.
                if (PressDialogButton(second)) return;
                first.Visible = false;   // couldn't press it: then "Just continue" is the only choice
                third.Visible = false;
                return;
            }
            second.Visible = false;
            first.Caption = "Save";
            first.TooltipText = "Save and go on";
            third.Caption = "Back";
            third.TooltipText = "Stay where you are";
        }
    }
}
