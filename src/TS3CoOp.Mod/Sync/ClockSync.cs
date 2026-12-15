using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        private static void OnGameSpeedChanged(Sims3.SimIFace.Gameflow.GameSpeed newSpeed, bool locked)
        {
            try
            {
                PublishState();
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        // On a client, the bridge tells us what the host's game is doing. Copy its speed and pause, and keep our clock close to
        // the host's: if we're ahead we wait for it, if we're behind we run faster until we've caught up.
        private static void ApplyFollow()
        {
            int seq = Mailbox.ReadInt(Mailbox.FollowSeqOffset);
            if (seq == 0)
            {
                // We're not following anyone: we're the clock (the host, or whoever took over while the host is away).
                StopFollowing();
                return;
            }

            // In CAS, build/buy or a menu the speed belongs to the game. Our GameStates call would clear its lock,
            // so wait: we don't remember this seq, so we try again on the next tick and apply it once we're back in live mode.
            if (Sims3.Gameplay.Gameflow.GameSpeedLocked || !GameStates.IsLiveState)
            {
                SetSyncMode(Mailbox.SyncWeAway);
                return;
            }

            // The bridge packs two things into the speed number: the speed in the low byte, the host's flags in the next one.
            int packed = Mailbox.ReadInt(Mailbox.FollowSpeedOffset);
            int hostSpeed = packed & 0xFF;
            int hostFlags = (packed >> 8) & 0xFF;
            if (hostSpeed > 4) { sLastFollowSeq = seq; return; }   // never trust what comes in from outside
            if (hostSpeed == 4) hostSpeed = 3;   // skip is unstable on clients, so use the fastest normal speed
            long hostTicks = (long)(uint)Mailbox.ReadInt(Mailbox.FollowTicksLowOffset) | ((long)Mailbox.ReadInt(Mailbox.FollowTicksHighOffset) << 32);

            bool release = false;
            if (seq != sLastFollowSeq)
            {
                sLastFollowSeq = seq;
                sLastFollowAt = DateTime.Now;
            }
            else
            {
                // No news. If the host went quiet while we were pausing or racing to catch up, let go,
                // or we'd wait for a clock that isn't coming.
                bool silent = (DateTime.Now - sLastFollowAt).TotalSeconds > 3.0;
                release = silent && (sSyncMode == Mailbox.SyncHolding || sSyncMode == Mailbox.SyncCatchingUp);
                if (!release) return;
            }

            int mode = Mailbox.SyncInStep;
            int wanted = hostSpeed;

            if ((hostFlags & Mailbox.FlagAway) != 0)
            {
                // The host is in build/buy or CAS. Its clock is stopped, so there's nothing to compare with. Keep running.
                mode = Mailbox.SyncHostAway;
            }
            else if (!release)
            {
                float drift = SimClock.ConvertFromTicks(SimClock.CurrentTicks - hostTicks, TimeUnit.Minutes);   // positive = we're ahead
                float tolerance = hostSpeed == 0 ? kToleranceMinutesPaused : kToleranceMinutes + 0.15f * SpeedRate(hostSpeed);
                float stop = tolerance * 0.5f;   // once we're correcting, keep going until well inside the band, so we don't flip at its edge

                if (drift > kMaxHoldMinutes || drift < -kMaxCatchUpMinutes) mode = Mailbox.SyncTooFar;
                // Ahead while the clock is paused: we're paused too, so there's nothing to hold. Count it as in step,
                // or replays would wait the whole pause. Once the clock runs again, being ahead means holding, as before.
                else if (hostSpeed != 0 && (drift > tolerance || (sSyncMode == Mailbox.SyncHolding && drift > stop))) mode = Mailbox.SyncHolding;
                else if (drift < -tolerance || (sSyncMode == Mailbox.SyncCatchingUp && drift < -stop)) mode = Mailbox.SyncCatchingUp;

                if (mode == Mailbox.SyncHolding) wanted = 0;   // wait for the host to catch up with us
                else if (mode == Mailbox.SyncCatchingUp) wanted = CatchUpSpeed(hostSpeed, -drift);
            }

            // Safety: a correction (starting or ending a hold or a catch-up) may change our speed at most once a second,
            // and never in the first second after a replayed interaction started. A real host pause/unpause is always followed at once.
            bool hostChanged = hostSpeed != sLastHostSpeed;
            sLastHostSpeed = hostSpeed;
            bool correcting = mode == Mailbox.SyncHolding || mode == Mailbox.SyncCatchingUp;
            bool wasCorrecting = sSyncMode == Mailbox.SyncHolding || sSyncMode == Mailbox.SyncCatchingUp;
            if ((correcting || wasCorrecting) && mode != sSyncMode && !hostChanged && !release)
            {
                DateTime now = DateTime.Now;
                if ((now - sLastCorrectionAt).TotalSeconds < 1.0 || (now - sReplayStartedAt).TotalSeconds < 1.0) return;   // the next host state tries again
                sLastCorrectionAt = now;
            }
            SetSyncMode(mode);

            Sims3.SimIFace.Gameflow.GameSpeed target = (Sims3.SimIFace.Gameflow.GameSpeed)wanted;
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != target)
                // GameStates sets the speed exactly. The other contexts would turn "pause while paused" into "play".
                Sims3.Gameplay.Gameflow.SetGameSpeed(target, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
        }

        // We just became the clock. If we were pausing or racing to correct our time, go back to the speed we were following,
        // or we'd stay paused (or at 3x) with nobody left to tell us otherwise.
        private static void StopFollowing()
        {
            sLastFollowSeq = 0;
            if (sSyncMode == Mailbox.SyncInStep) return;
            int mode = sSyncMode;
            SetSyncMode(Mailbox.SyncInStep);
            bool correcting = mode == Mailbox.SyncHolding || mode == Mailbox.SyncCatchingUp;
            if (correcting && sLastHostSpeed >= 0 && !Sims3.Gameplay.Gameflow.GameSpeedLocked && GameStates.IsLiveState)
                Sims3.Gameplay.Gameflow.SetGameSpeed((Sims3.SimIFace.Gameflow.GameSpeed)sLastHostSpeed,
                    Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
            sLastHostSpeed = -1;   // so the first state we follow later is applied at once
        }

        // Sim minutes per real second at each speed, roughly: the game runs Normal, Double and Triple at 1x, 3x and 10x.
        private static float SpeedRate(int speed)
        {
            if (speed == 2) return 3f;
            if (speed == 3) return 10f;
            return 1f;
        }

        // How fast to run to catch up: 10x while we're more than 3 sim minutes behind, 3x for the last bit. Never slower than the clock.
        private static int CatchUpSpeed(int hostSpeed, float behindMinutes)
        {
            int speed = behindMinutes > 3f ? 3 : 2;
            return hostSpeed > speed ? hostSpeed : speed;
        }

        // Tells the bridge what the correction is doing, so it can show it. Only writes when it changes.
        private static void SetSyncMode(int mode)
        {
            if (mode == sSyncMode) return;
            sSyncMode = mode;
            Mailbox.WriteInt(Mailbox.SyncModeOffset, mode);
        }
    }
}
