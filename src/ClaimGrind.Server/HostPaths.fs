namespace ClaimGrind.Server

[<RequireQualifiedAccess>]
type internal HealthTarget =
    | Live
    | Ready
    | Primary
    | Recovery
    | Identity

type internal HostPath = { Path: string; LogName: string }

type internal HealthPath =
    {
        Target: HealthTarget
        Name: string
        Route: HostPath
        Description: string
    }

/// The non-API health and authentication endpoints and their request-log identities.
module internal HostPaths =
    let private route path logName = { Path = path; LogName = logName }

    let private healthRoute target name description =
        {
            Target = target
            Name = name
            Route = route ("/health/" + name) ("health." + name)
            Description = description
        }

    let health =
        [
            healthRoute HealthTarget.Live "live" "Check whether the HTTPS listener is running."
            healthRoute HealthTarget.Ready "ready" "Check whether the host is accepting requests."
            healthRoute HealthTarget.Primary "primary" "Check primary database readiness."
            healthRoute HealthTarget.Recovery "recovery" "Check independent recovery admission."
            healthRoute
                HealthTarget.Identity
                "identity"
                "Check whether the issuer metadata is available."
        ]

    let login = route "/auth/login" "auth.login"
    let signInCallback = route "/signin-oidc" "auth.callback"
    let remoteSignOut = route "/signout-oidc" "auth.signout"
    let signOutCallback = route "/signout-callback-oidc" "auth.signout"
    let authentication = [ login; signInCallback; remoteSignOut; signOutCallback ]

    let all = (health |> List.map _.Route) @ authentication

    let logName =
        let paths = all |> List.map (fun route -> route.Path, route.LogName) |> Map.ofList
        fun path -> Map.tryFind path paths
