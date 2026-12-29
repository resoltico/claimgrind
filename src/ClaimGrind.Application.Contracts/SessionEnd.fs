namespace ClaimGrind.Application.Contracts

open System

/// Which limit ends a browser session first.
[<RequireQualifiedAccess>]
type SessionLimit =
    /// Nobody did anything for a while. The person can still keep the session.
    | Idle
    /// The time since the sign-in is over. Only a new sign-in helps.
    | SignIn

/// When a browser session ends if nobody does anything more.
type SessionEnd =
    {
        Limit: SessionLimit
        Remaining: TimeSpan
        /// How long before the end the person is told.
        Notice: TimeSpan
    }

module SessionEnd =
    let longestNotice = TimeSpan.FromMinutes 2.

    /// A third of a short idle limit, so that the notice never covers most of it.
    let private notice (idle: TimeSpan) = min longestNotice (idle / 3.)

    let from
        (instant: DateTimeOffset)
        (activity: DateTimeOffset)
        (idle: TimeSpan)
        (expiry: DateTimeOffset)
        =
        let idleEnd = activity + idle

        let limit, ends =
            if idleEnd < expiry then
                SessionLimit.Idle, idleEnd
            else
                SessionLimit.SignIn, expiry

        {
            Limit = limit
            Remaining = max TimeSpan.Zero (ends - instant)
            Notice = notice idle
        }
