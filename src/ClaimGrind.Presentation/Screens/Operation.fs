namespace ClaimGrind.Presentation

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module OperationScreen =
    let pending finalAt =
        Screen.create
            [
                region
                    RegionRole.Notice
                    None
                    (RegionContent.Notice
                        [
                            {
                                MessageId = "label.operationPending"
                                Reason = Some(PresentedValue.Instant finalAt)
                                Arguments = Map.empty
                                Tone = NoticeTone.Info
                            }
                        ])
            ]

    let notAccepted () =
        Screen.create
            [
                region
                    RegionRole.Notice
                    None
                    (RegionContent.Notice
                        [
                            {
                                MessageId = "label.operationNotAccepted"
                                Reason = None
                                Arguments = Map.empty
                                Tone = NoticeTone.Final
                            }
                        ])
            ]
