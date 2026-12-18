using System;

namespace BalantroConnector.App
{
    /// <summary>
    /// 1.7.15: the connector's idle logout, as pure logic (the window feeds it; tested without a window).
    ///
    ///  - Only the operator's own input counts: <see cref="Input"/> is called for mouse buttons, wheel, keys and real mouse
    ///    movement in the connector's windows (UI/IdleWatch). Timers, automatic list refreshes, the auto pull and a running
    ///    Pull / Push never call it, so they never keep the login alive.
    ///  - <see cref="Check"/> says what to do now: nothing, show the warning, log out - or wait, when the time is over while an
    ///    action (Pull / Push / delete) is running: a running action is never interrupted; the logout follows when it ends.
    /// </summary>
    public sealed class IdleTracker
    {
        public enum State { Active, Warning, LogoutNow, LogoutWhenActionEnds }

        public readonly TimeSpan Timeout, Warning;
        public DateTime LastInputUtc { get; private set; }

        public IdleTracker(TimeSpan timeout, TimeSpan warning, DateTime nowUtc)
        {
            Timeout = timeout;
            Warning = warning < TimeSpan.Zero ? TimeSpan.Zero : (timeout > TimeSpan.Zero && warning >= timeout ? TimeSpan.FromTicks(timeout.Ticks / 2) : warning);
            LastInputUtc = nowUtc;
        }

        /// <summary>zero or negative timeout = idle logout switched off (IdleLogoutMinutes = 0)</summary>
        public bool Enabled { get { return Timeout > TimeSpan.Zero; } }

        public void Input(DateTime nowUtc)
        {
            if (nowUtc > LastInputUtc) LastInputUtc = nowUtc;
        }

        public TimeSpan Idle(DateTime nowUtc) { return nowUtc > LastInputUtc ? nowUtc - LastInputUtc : TimeSpan.Zero; }

        public TimeSpan Remaining(DateTime nowUtc)
        {
            var r = Timeout - Idle(nowUtc);
            return r > TimeSpan.Zero ? r : TimeSpan.Zero;
        }

        /// <param name="actionRunning">a Pull, Push, delete or connect is running (it is not interrupted)</param>
        public State Check(DateTime nowUtc, bool actionRunning)
        {
            if (!Enabled) return State.Active;
            var idle = Idle(nowUtc);
            if (idle >= Timeout) return actionRunning ? State.LogoutWhenActionEnds : State.LogoutNow;
            if (!actionRunning && Warning > TimeSpan.Zero && idle >= Timeout - Warning) return State.Warning;
            return State.Active;
        }

        /// <summary>"2 hours" / "90 minutes"</summary>
        public static string Text(TimeSpan t)
        {
            int m = (int)Math.Round(t.TotalMinutes);
            if (m > 0 && m % 60 == 0) return (m / 60) + (m == 60 ? " hour" : " hours");
            return m + (m == 1 ? " minute" : " minutes");
        }
    }
}
