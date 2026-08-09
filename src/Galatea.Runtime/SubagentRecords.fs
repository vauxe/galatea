namespace Galatea.Runtime

module SubagentRecords =
    let start = SubagentStore.start
    let steer = SubagentCommands.steer
    let cancel = SubagentCommands.cancel
    let finish = SubagentCommands.finish
    let openSubagent = SubagentReads.openSubagent
    let tryOpenByStartAction = SubagentReads.tryOpenByStartAction
    let tryCommand = SubagentReads.tryCommand
    let history = SubagentReads.history
    let tryPendingEvent = SubagentReads.tryPendingEvent
