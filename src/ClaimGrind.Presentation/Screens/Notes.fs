namespace ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ScreenEntries

module NotesScreen =
    let entries note =
        [
            value
                "noteText"
                "field.noteText.label"
                Prominence.Secondary
                (Note.text note |> optional (NoteText.format >> PresentedValue.Narrative))
        ]

    let table caseId (notes: CaseNotes) =
        let definitions =
            [
                column
                    "noteText"
                    "field.noteText.label"
                    Prominence.Secondary
                    false
                    (fun (item: NoteReadModel) ->
                        PresentedValue.Narrative(NoteText.format item.Text))
                column "recordedBy" "label.recordedBy" Prominence.Primary false (fun item ->
                    PresentedValue.Actor item.RecordedBy)
                column "recordedAt" "label.recordedAt" Prominence.Primary false (fun item ->
                    PresentedValue.Instant item.RecordedAt)
            ]

        ScreenEntries.tableWithControls
            (fun (item: NoteReadModel) -> NoteId.format item.NoteId)
            (fun item ->
                Some
                    {
                        Summary = None
                        Highlights = []
                        Sections =
                            [
                                section
                                    "label.technicalDetails"
                                    [
                                        value
                                            "noteText"
                                            "field.noteText.label"
                                            Prominence.Detail
                                            (PresentedValue.Narrative(NoteText.format item.Text))
                                        value
                                            "noteId"
                                            "field.noteId.label"
                                            Prominence.Detail
                                            (PresentedValue.Identifier(NoteId.format item.NoteId))
                                    ]
                            ]
                    })
            definitions
            (fun item -> None, TaskAffordances.noteRemove caseId item)
            notes.Items

    let page (page: CaseNotesPage) =
        Screen.create
            [
                entryRegion
                    RegionRole.Identity
                    None
                    [
                        value
                            "caseReference"
                            "field.caseReference.label"
                            Prominence.Primary
                            (PresentedValue.Reference page.Reference)
                    ]
                region
                    RegionRole.Notes
                    (Some "section.notes.label")
                    (RegionContent.Table(table page.CaseId page.Notes))
                |> withEmpty "empty.notes"
                |> withCount "notes" page.Notes.Count
            ]

    let document (value: CaseNotesPage) =
        HumanDocument.snapshot
            value.Basis
            (page value)
            DocumentSubject.List
            (if value.Notes.CanAdd then
                 [ TaskAffordances.noteAdd value.CaseId ]
             else
                 [])
            [
                NamedLink.create
                    "field.caseReference.label"
                    LinkRelation.OpenCase
                    (Link.caseById value.CaseId)
            ]
            value.NextCursor
            HumanDisclosure.Current
            None
