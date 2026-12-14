namespace ClaimGrind.TestSupport

open System.Runtime.CompilerServices

[<assembly: InternalsVisibleTo("ClaimGrind.Tests")>]
[<assembly: InternalsVisibleTo("ClaimGrind.IntegrationTests")>]
[<assembly: InternalsVisibleTo("ClaimGrind.ServerTests")>]
[<assembly: InternalsVisibleTo("ClaimGrind.AcceptanceTests")>]
do ()
