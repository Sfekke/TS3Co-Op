using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // Client: the player wants a household of their own. Remember which households exist now, then open Edit Town, where the
        // game's own "Create New Household" makes it. Once it's placed on a free lot and we're back in live mode, FindNewHousehold sees it.
        private static void StartNewHousehold()
        {
            sHouseholdsBefore = new System.Collections.Generic.Dictionary<ulong, bool>();
            foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
                if (h != null) sHouseholdsBefore[h.HouseholdId] = true;
            if (!OpenEditTownWithoutSaving()) { sHouseholdsBefore = null; return; }
            Notify("Edit Town: click Create New Household, make your Sims, and place them on a free lot. Back in live mode, "
                + "TS3Co-Op sends them to the host. Until then you share the current household.");
        }

        // Edit Town without "Save first?". The game's own Edit Town button (OptionsModel.EditTown) checks the three things below, then
        // GameStates.TransitionToEditTown -> InWorldState.GotoEditTown, which in live mode always asks PromptedSave() (Save and continue /
        // Continue / Cancel). "Continue" only calls InWorldState.GotoSubState(EditTown), so we call that directly. It's internal, so by
        // reflection; if that ever fails we fall back to the game's way, with its question. Our save is the host's anyway: never save here.
        // Returns false when Edit Town can't open now (the player was told why).
        private static bool OpenEditTownWithoutSaving()
        {
            if (!Sims3.UI.GameEntry.EditTownController.EditTownEnabled) { Notify("Edit Town isn't available right now."); return false; }
            Sims3.Gameplay.Core.Lot home = null;
            Sims3.Gameplay.Actors.Sim selected = Sims3.Gameplay.Core.PlumbBob.SelectedActor;
            if (selected != null && selected.Household != null) home = selected.Household.LotHome;
            string failReason = null;
            if (!Sims3.Gameplay.InWorldSubState.IsEditTownValid(home, ref failReason))
            {
                Notify("Edit Town can't open right now (" + (failReason == null ? "the game says no" : failReason) + "). Try again in a moment.");
                return false;
            }
            string tnsKey;
            if (Sims3.SimIFace.Gameflow.Singleton != null && Sims3.SimIFace.Gameflow.Singleton.IsSaveDisabled(out tnsKey))
            {
                Notify("Edit Town can't open right now: the game doesn't allow it here.");
                return false;
            }
            try
            {
                System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                System.Reflection.FieldInfo quitting = typeof(GameStates).GetField("mQuitting", any | System.Reflection.BindingFlags.Static);
                if (quitting != null && (bool)quitting.GetValue(null)) return false;   // the game is closing
                System.Reflection.FieldInfo single = typeof(GameStates).GetField("sSingleton", any | System.Reflection.BindingFlags.Static);
                System.Reflection.FieldInfo inWorldField = typeof(GameStates).GetField("mInWorldState", any | System.Reflection.BindingFlags.Instance);
                System.Reflection.MethodInfo go = typeof(InWorldState).GetMethod("GotoSubState", any | System.Reflection.BindingFlags.Instance,
                    null, new Type[] { typeof(InWorldState.SubState) }, null);
                object states = single != null ? single.GetValue(null) : null;
                object inWorld = states != null && inWorldField != null ? inWorldField.GetValue(states) : null;
                if (inWorld != null && go != null)
                {
                    go.Invoke(inWorld, new object[] { InWorldState.SubState.EditTown });
                    WatchOurEditTown(true);   // and on the way back: our own Save / Back to Edit Town question
                    return true;
                }
            }
            catch (Exception) { }
            GameStates.TransitionToEditTown();   // the game's way: it asks about saving. Pick "Continue" (don't save).
            Notify("TS3Co-Op couldn't skip the save question: pick Continue, not Save.");
            WatchOurEditTown(true);
            return true;
        }

        // ---- Leaving the Edit Town we opened: "Save" / "Back to Edit Town" (round 8) ----
        // The game's way back: EditTownPuck.mReturnToLiveButton.Click -> OnReturnToLive -> task ReturnToLive -> EditTownModel.ExitEditTown
        // -> GameStates.TransitionToReturnState -> InWorldState.GotoSubState(LiveMode), which asks EditTownState.WillExit -> the
        // clipboard question, then PromptedSave() "Save and continue / Just continue / Cancel". Nothing skips that question, and
        // "Just continue" would leave the new household out of the save. So in the Edit Town we opened, the Return button gets our
        // handler instead: our question, then the save PromptedSave itself does (OptionsModel.SaveGame(true)), then the rest of
        // GotoSubState without WillExit (the question we just answered). Dialogs stay on the whole time. Anything missing or
        // failing: the button goes back to the game, which asks its own question.
        private static bool sOurEditTown = false;       // watching the Edit Town we opened
        private static bool sInEditTownNow = false;     // we saw Edit Town at the last pump (so we notice each time it opens)
        private static object sHookedPuck = null;       // the Edit Town panel whose Return button is ours right now
        private static bool sReturnAskOpen = false;     // our question is on screen

        private const System.Reflection.BindingFlags kAnyInstance = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        private const System.Reflection.BindingFlags kAnyStatic = System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

        // start = true when we open it. Then every pump: hook the Return button while Edit Town is up; done once back in live mode.
        private static void WatchOurEditTown(bool start)
        {
            if (start) { sOurEditTown = true; sInEditTownNow = false; sHookedPuck = null; sReturnAskOpen = false; return; }
            object state = Sims3.Gameplay.GameStates.GetInWorldSubState();
            if (state is Sims3.Gameplay.EditTownState)
            {
                if (!sInEditTownNow) sHookedPuck = null;   // just opened (again, e.g. back from CAS): a new panel, hook it again
                sInEditTownNow = true;
                HookReturnButton();
            }
            else if (state is Sims3.Gameplay.LiveModeState && sInEditTownNow)
            {
                sOurEditTown = false;   // back in live mode: done
                sInEditTownNow = false;
                sHookedPuck = null;
            }
            else sInEditTownNow = false;   // CAS, build mode...: Edit Town makes a new panel when it comes back
        }

        // EditTownPuck is internal in UI.dll: always by name, never typeof().
        private static Type EditTownPuckType()
        {
            return typeof(Sims3.UI.WindowBase).Assembly.GetType("Sims3.UI.GameEntry.EditTownPuck", false);
        }

        private static object EditTownPanel()
        {
            Type puckType = EditTownPuckType();
            if (puckType == null) return null;
            System.Reflection.PropertyInfo instance = puckType.GetProperty("Instance", kAnyStatic);
            return instance == null ? null : instance.GetValue(null, null);
        }

        // The Return button and the game's own handler on it, read by name.
        private static bool ReturnButton(object puck, out Sims3.UI.Button button, out Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs> theirs)
        {
            button = null;
            theirs = null;
            Type puckType = EditTownPuckType();
            if (puckType == null || puck == null) return false;
            System.Reflection.FieldInfo field = puckType.GetField("mReturnToLiveButton", kAnyInstance);
            System.Reflection.MethodInfo method = puckType.GetMethod("OnReturnToLive", kAnyInstance, null,
                new Type[] { typeof(Sims3.UI.WindowBase), typeof(Sims3.UI.UIButtonClickEventArgs) }, null);
            if (field == null || method == null) return false;
            button = field.GetValue(puck) as Sims3.UI.Button;
            if (button == null) return false;
            theirs = (Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs>)Delegate.CreateDelegate(
                typeof(Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs>), puck, method);
            return true;
        }

        private static void HookReturnButton()
        {
            object puck = EditTownPanel();
            if (puck == null || puck == sHookedPuck) return;
            sHookedPuck = puck;   // one try per panel
            try
            {
                Sims3.UI.Button button;
                Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs> theirs;
                if (!ReturnButton(puck, out button, out theirs))
                {
                    Notify("TS3Co-Op can't reach Edit Town's Return button: the game will ask about saving. Pick Save and continue.");
                    return;
                }
                Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs> ours =
                    new Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs>(OnOurReturnClick);
                button.Click -= theirs;   // the same target and method count as equal, so this takes the game's one off
                button.Click -= ours;     // never twice
                button.Click += ours;
            }
            catch (Exception ex) { Notify("TS3Co-Op couldn't take over Edit Town's Return button (" + ex.Message + "): the game will ask about saving. Pick Save and continue."); }
        }

        // The button goes back to the game (its own handler and question).
        private static void GiveButtonBack(object puck)
        {
            try
            {
                Sims3.UI.Button button;
                Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs> theirs;
                if (!ReturnButton(puck, out button, out theirs)) return;
                button.Click -= new Sims3.UI.UIEventHandler<Sims3.UI.UIButtonClickEventArgs>(OnOurReturnClick);
                button.Click -= theirs;
                button.Click += theirs;
            }
            catch (Exception) { }
        }

        private static void SetExiting(object puck, bool value)
        {
            try
            {
                System.Reflection.FieldInfo exiting = EditTownPuckType().GetField("mExitingGameEntry", kAnyInstance);
                if (exiting != null) exiting.SetValue(puck, value);
            }
            catch (Exception) { }
        }

        // Our click handler: what OnReturnToLive does first, then our question in a task (dialogs need one).
        private static void OnOurReturnClick(Sims3.UI.WindowBase sender, Sims3.UI.UIButtonClickEventArgs eventArgs)
        {
            eventArgs.Handled = true;
            object puck = sHookedPuck;
            if (puck == null || sReturnAskOpen) return;
            try
            {
                System.Reflection.FieldInfo exiting = EditTownPuckType().GetField("mExitingGameEntry", kAnyInstance);
                if (exiting != null && (bool)exiting.GetValue(puck)) return;   // already on its way out
                if (exiting != null) exiting.SetValue(puck, true);
                System.Reflection.FieldInfo ploppables = EditTownPuckType().GetField("mIsInPloppablesMode", kAnyInstance);
                if (ploppables != null && (bool)ploppables.GetValue(puck))
                {
                    System.Reflection.MethodInfo leave = EditTownPuckType().GetMethod("ExitNeighborhoodPloppablesMode", kAnyInstance);
                    if (leave != null) leave.Invoke(puck, new object[] { false });
                }
            }
            catch (Exception) { }
            sReturnAskOpen = true;
            StartTask(new Sims3.UI.Function(AskSaveAndReturn));
        }

        // "Save" / "Back to Edit Town". Save: the game's save, then live mode without the game's question.
        private static void AskSaveAndReturn()
        {
            object puck = sHookedPuck;
            try
            {
                if (puck == null) return;
                if (!TwoButtonDialog.Show("Save and go back to live mode?\nThe other players need what you did in Edit Town (your new household) "
                    + "in the save, so leaving without saving isn't possible here.", "Save", "Back to Edit Town"))
                {
                    SetExiting(puck, false);   // stay in Edit Town, the button works again
                    return;
                }
                string why = SaveAndLeaveEditTown(puck);
                if (why == null) return;
                SetExiting(puck, false);
                if (why.Length == 0) return;   // the player chose to stay (the Edit Town clipboard question)
                GiveButtonBack(puck);
                Notify("TS3Co-Op: " + why + " Click Return to game again: the game asks, pick Save and continue.");
            }
            catch (Exception ex)
            {
                SetExiting(puck, false);
                GiveButtonBack(puck);
                Notify("TS3Co-Op: leaving Edit Town failed (" + ex.Message + "). Click Return to game again: the game asks, pick Save and continue.");
            }
            finally { sReturnAskOpen = false; }
        }

        // Returns null when saved and on the way to live mode, "" when the player chose to stay, otherwise why not.
        private static string SaveAndLeaveEditTown(object puck)
        {
            Sims3.UI.IOptionsModel options = Sims3.UI.Responder.Instance.OptionsModel;
            if (options == null) return "the game's options aren't there.";
            if (options.SaveGameInProgress) return "the game is already saving.";

            // WillExit's first question: a non-empty Edit Town clipboard. Its own dialog; false = the player wants to stay.
            System.Reflection.MethodInfo clipboard = typeof(Sims3.UI.GameEntry.EditTownController).GetMethod("PromptForNonEmptyClipboard",
                kAnyStatic, null, Type.EmptyTypes, null);
            if (clipboard != null && !(bool)clipboard.Invoke(null, null)) return "";

            // Everything for the switch, found BEFORE saving: if something is missing, the game's own way (with its question) is used.
            object inWorld;
            System.Reflection.MethodInfo setNext;
            object machine;
            if (!FindLiveSwitch(out inWorld, out machine, out setNext)) return "can't switch to live mode by itself.";

            if (options.SaveName == null || options.SaveName.Length == 0) options.SaveName = GameStates.LoadFileName;
            if (!options.SaveGame(true)) return "the game didn't save.";   // the same call as "Save and continue"

            try
            {
                CallPuck(puck, "HidePanels", new object[0]);                 // what ReturnToLive does before it leaves
                CallPuck(puck, "UpdateBackButton", new object[] { true });
                SwitchToLive(inWorld, machine, setNext);
                Notify("TS3Co-Op: saved. Back to live mode.");
                return null;
            }
            catch (Exception ex)
            {
                CallPuck(puck, "UpdateBackButton", new object[] { false });
                return "saved, but couldn't switch to live mode by itself (" + ex.Message + "); the game will ask again, pick Just continue.";
            }
        }

        private static void CallPuck(object puck, string name, object[] args)
        {
            try
            {
                foreach (System.Reflection.MethodInfo m in EditTownPuckType().GetMethods(kAnyInstance))
                    if (m.Name == name && m.GetParameters().Length == args.Length) { m.Invoke(puck, args); return; }
            }
            catch (Exception) { }
        }

        // GameStates.sSingleton.mInWorldState, its mStateMachine and StateMachine.SetNextState(int). All internal/private: reflection.
        private static bool FindLiveSwitch(out object inWorld, out object machine, out System.Reflection.MethodInfo setNext)
        {
            inWorld = null; machine = null; setNext = null;
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.EditTownState)) return false;
            System.Reflection.PropertyInfo switching = typeof(GameStates).GetProperty("IsCurrentlySwitchingSubStates", kAnyStatic);
            if (switching != null && (bool)switching.GetValue(null, null)) return false;
            System.Reflection.FieldInfo single = typeof(GameStates).GetField("sSingleton", kAnyStatic);
            System.Reflection.FieldInfo inWorldField = typeof(GameStates).GetField("mInWorldState", kAnyInstance);
            object states = single != null ? single.GetValue(null) : null;
            inWorld = states != null && inWorldField != null ? inWorldField.GetValue(states) : null;
            if (inWorld == null) return false;
            Type t = inWorld.GetType();
            System.Reflection.FieldInfo machineField = t.GetField("mStateMachine", kAnyInstance);
            machine = machineField != null ? machineField.GetValue(inWorld) : null;
            if (machine == null) return false;
            setNext = machine.GetType().GetMethod("SetNextState", kAnyInstance, null, new Type[] { typeof(int) }, null);
            return setNext != null && t.GetField("mPrevStateId", kAnyInstance) != null && t.GetField("mNextStateId", kAnyInstance) != null
                && t.GetField("mSubStates", kAnyInstance) != null;
        }

        // InWorldState.GotoSubState(LiveMode) minus the WillExit question (already answered: saved). Same steps in the same order:
        // previous/next state, every sub state's return state, the cursor, the InWorldSubStateChanging event, then SetNextState.
        // (Skipped: the online-account TNS bits and the build/buy store TNS cleanup, which don't apply when leaving Edit Town.)
        private static void SwitchToLive(object inWorld, object machine, System.Reflection.MethodInfo setNext)
        {
            Type t = inWorld.GetType();
            InWorldState.SubState live = InWorldState.SubState.LiveMode;
            InWorldState.SubState prev = InWorldState.SubState.EditTown;
            t.GetField("mPrevStateId", kAnyInstance).SetValue(inWorld, prev);
            t.GetField("mNextStateId", kAnyInstance).SetValue(inWorld, live);
            Array subs = t.GetField("mSubStates", kAnyInstance).GetValue(inWorld) as Array;
            if (subs != null)
                foreach (object sub in subs)
                {
                    if (sub == null) continue;
                    System.Reflection.MethodInfo update = sub.GetType().GetMethod("UpdateReturnState", kAnyInstance, null,
                        new Type[] { typeof(InWorldState.SubState) }, null);
                    if (update != null) update.Invoke(sub, new object[] { live });
                }
            try
            {
                System.Reflection.MethodInfo getScene = typeof(Sims3.UI.UIManager).GetMethod("GetSceneWindow", kAnyStatic, null, Type.EmptyTypes, null);
                object scene = getScene != null ? getScene.Invoke(null, null) : null;
                System.Reflection.PropertyInfo cursor = scene != null ? scene.GetType().GetProperty("CursorID", kAnyInstance) : null;
                if (cursor != null) cursor.SetValue(scene, 0u, null);
            }
            catch (Exception) { }
            System.Reflection.FieldInfo changing = t.GetField("InWorldSubStateChanging", kAnyStatic);
            Delegate handlers = changing != null ? changing.GetValue(null) as Delegate : null;
            if (handlers != null) handlers.DynamicInvoke(new object[] { prev, live });
            setNext.Invoke(machine, new object[] { (int)live });
        }
    }
}
