namespace ClaimGrind.Application.Storage

open System.Data
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat
open Npgsql

module internal EncryptionBudget =
    /// Whether the generation is active and has room for the encryptions, which are then spent.
    let private spend (source: NpgsqlDataSource) (generation: System.Guid) (count: int64) token =
        DatabaseSession.transaction source IsolationLevel.ReadCommitted token (fun connection tx ->
            task {
                let! _ = WitnessPrimary.configureDisclosure connection token

                let! rows =
                    DatabaseSession.rows
                        connection
                        "SELECT claimgrind.reserve_encryptions($1,$2)"
                        [| box generation; box count |]
                        token

                do! DatabaseSession.commitReservation tx token
                return DatabaseSession.value<bool> 0 (List.exactlyOne rows)
            })

    let reserve source generation count token =
        task {
            try
                let! reserved = spend source generation count token
                return Ok reserved
            with error ->
                return Error(Transactions.failure false error)
        }

    /// Answers the active generation. Every failure keeps its cause for the owner.
    let reserveActive source count token =
        let activeGeneration () =
            DatabaseSession.read source token (fun connection ->
                task {
                    do! AdministrationAdmission.require connection token
                    let! _ = Baseline.require connection token
                    let! active, _ = Baseline.keyGenerations connection token
                    return active
                })

        task {
            let! first = activeGeneration ()
            let mutable active = first
            let mutable reserved = false

            while not reserved do
                let! spent = spend source active count token
                reserved <- spent

                if not spent then
                    // Refused either for want of room or because a rotation came between.
                    let! current = activeGeneration ()

                    if current = active then
                        raise (OperatorFaultException OperatorFault.EncryptionBudgetExhausted)

                    active <- current

            return active
        }
