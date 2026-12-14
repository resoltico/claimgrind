namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain

module Paging =
    [<Literal>]
    let DefaultPageSize = 50

    [<Literal>]
    let MaximumPageSize = 50

    [<Literal>]
    let MaximumCaseCursorCharacters = 16384

    [<Literal>]
    let MaximumAccessRequestCursorCharacters = 32768

    [<Literal>]
    let MaximumDisclosureTrailCursorCharacters = 512

    [<Literal>]
    let MaximumActorCursorCharacters = 512

    /// The opaque timeline cursor includes authenticated encryption framing and a revision range.
    [<Literal>]
    let MaximumTimelineCursorCharacters = 640

    /// Full timeline values and generic detail views must fit the bounded response envelope.
    [<Literal>]
    let MaximumTimelinePageSize = 10

/// Payment page bounds are independent of the total active-entry count.
module PaymentPaging =
    [<Literal>]
    let DefaultLimit = 20

    [<Literal>]
    let MaximumLimit = 50

    [<Literal>]
    let PreviewLimit = 3

/// Notes are bounded independently from general directory and case-list pages.
module NotePaging =
    [<Literal>]
    let DefaultLimit = 20

    [<Literal>]
    let MaximumLimit = 20
