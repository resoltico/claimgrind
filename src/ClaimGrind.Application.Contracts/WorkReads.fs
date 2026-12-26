namespace ClaimGrind.Application.Contracts

open System
open ClaimGrind.Domain

type ReminderRead =
    {
        Basis: WorkDateBasis
        Item: ReminderReadModel
    }

type ReminderPage =
    {
        Basis: WorkDateBasis
        Items: ReminderReadModel list
        NextCursor: string option
        /// The list changed, as `ListTraversal` defines it. Always false on a first page.
        ListChanged: bool
        ViewCounts: ReminderViewCount list
    }
