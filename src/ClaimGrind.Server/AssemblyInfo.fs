namespace ClaimGrind.Server

open System.Runtime.CompilerServices

[<assembly: InternalsVisibleTo("ClaimGrind.Tests")>]
[<assembly: InternalsVisibleTo("ClaimGrind.ServerTests")>]
[<assembly: InternalsVisibleTo("ClaimGrind.IntegrationTests")>]
[<assembly: InternalsVisibleTo("ClaimGrind.TestSupport")>]
[<assembly: InternalsVisibleTo("ClaimGrind.RelayFuzz")>]
do ()
