/// The sign-in method synthetic identity providers state, and the setting that accepts it. Tests of
/// everything after a proven sign-in use it; tests of the rule itself use their own lists.
module ClaimGrind.TestSupport.SyntheticMethod

open System.Security.Claims
open ClaimGrind.Server

[<Literal>]
let Name = "synthetic"

let accepted =
    match AcceptedMethods.parse Name with
    | Ok methods -> methods
    | Error problems -> failwithf "The synthetic method is refused: %A" problems

let claim () = Claim("amr", Name)
