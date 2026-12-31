namespace ClaimGrind.Application

open System

/// How much sign-in state the installation keeps. The store applies these; it does not set them.
module SessionLimits =
    /// How long a person has to finish signing in.
    let flowLifetime = TimeSpan.FromMinutes 15.

    /// Sign-ins under way for the whole installation. At the limit a new one is refused.
    let flowCapacity = 10_000L

    /// Live sessions of the whole installation. At the limit a new one is refused.
    let sessionCapacity = 10_000L

    /// More live sessions than this for one person end those with the oldest activity.
    let perPerson = 20
