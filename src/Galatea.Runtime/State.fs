namespace Galatea.Runtime

module State =
    let readPending = StateReader.readPending
    let internal loadInTransaction = StateReader.loadInTransaction
    let internal loadHistoryInTransaction = StateReader.loadHistoryInTransaction

    let internal loadCurrentViewsInTransaction =
        StateReader.loadCurrentViewsInTransaction

    let internal validateStateContent = StateReader.validateStateContent
    let internal replaceViews = StatePersistence.replaceViews
    let internal currentInputKey = RevisionRead.currentInputKey
    let internal currentRevision = RevisionRead.currentRevision
