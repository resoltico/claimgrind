namespace ClaimGrind.Server

open System.Text.Json

[<RequireQualifiedAccess>]
type internal HealthTarget =
    | Live
    | Started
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
        /// Answered on the public HTTPS origin, with its status only; every target is answered
        /// with its reasons on the writer's private health socket.
        Public: bool
        Description: string
    }

/// The non-API health and authentication endpoints and their request-log identities.
module internal HostPaths =
    let private route path logName = { Path = path; LogName = logName }

    let private healthRoute target name isPublic description =
        {
            Target = target
            Name = name
            Route = route ("/health/" + name) ("health." + name)
            Public = isPublic
            Description = description
        }

    let health =
        [
            healthRoute HealthTarget.Live "live" true "Check whether the HTTPS listener is running."
            healthRoute
                HealthTarget.Started
                "started"
                false
                "Check whether the writer has started and is not stopping."
            healthRoute
                HealthTarget.Ready
                "ready"
                true
                "Check whether the host is accepting requests."
            healthRoute HealthTarget.Primary "primary" false "Check primary database readiness."
            healthRoute
                HealthTarget.Recovery
                "recovery"
                false
                "Check independent recovery admission."
            healthRoute
                HealthTarget.Identity
                "identity"
                false
                "Check whether the issuer metadata is available."
        ]

    let private authRoutes =
        use input =
            typeof<HealthTarget>
                .Assembly.GetManifestResourceStream("ClaimGrind.HostAuthRoutes.json")
            |> nonNull

        use document = JsonDocument.Parse input

        document.RootElement.EnumerateObject()
        |> Seq.map (fun entry -> entry.Name, entry.Value.GetString() |> nonNull)
        |> Map.ofSeq

    let login = route authRoutes["login"] "auth.login"
    let signInCallback = route authRoutes["signInCallback"] "auth.callback"
    let signOutCallback = route authRoutes["signOutCallback"] "auth.signout"
    let approvalCallback = route authRoutes["approvalCallback"] "auth.approval"
    /// The provider posts a signed logout token here. It is no part of a browser's sign-in.
    let providerSignOut = route authRoutes["providerSignOut"] "auth.provider-signout"
    let authentication = [ login; signInCallback; signOutCallback; approvalCallback ]

    let all = (health |> List.map _.Route) @ authentication @ [ providerSignOut ]

    let logName =
        let paths = all |> List.map (fun route -> route.Path, route.LogName) |> Map.ofList
        fun path -> Map.tryFind path paths
