namespace ClaimGrind.Presentation

open ClaimGrind.Domain

module CollectionPresentation =
    let private prefix collection =
        "collection." + TaskCollectionId.key collection

    let labelId =
        function
        | TaskCollectionId.Parties -> "field.parties.label"
        | TaskCollectionId.PeopleGrants -> "field.grants.label"

    let itemLabelId collection = prefix collection + ".item"
    let addLabelId collection = prefix collection + ".add"
    let removeLabelId collection = prefix collection + ".remove"
