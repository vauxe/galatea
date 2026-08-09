namespace Galatea.Runtime

open System
open System.Globalization
open System.IO
open Galatea.Core
open Microsoft.Data.Sqlite

module internal RevisionRead =

    let private revision value =
        Revision.tryCreate value
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid stored revision: %A" failure))

    let internal currentInputKey =
        function
        | ContextCurrentRef.Capabilities thread -> "capabilities", ThreadId.toText thread
        | ContextCurrentRef.Required(RequiredContextRef.OpenOperation action) ->
            "required_open_operation", ActionId.toText action
        | ContextCurrentRef.Required(RequiredContextRef.Capability name) ->
            "required_capability", ProposalItemName.value name
        | ContextCurrentRef.Required(RequiredContextRef.Limit name) -> "required_limit", ProposalItemName.value name
        | target -> invalidArg (nameof target) "the target is not a persisted external current input"

    let internal currentRevision (connection: SqliteConnection) (transaction: SqliteTransaction) target =
        let scalar (sql: string) (parameters: (string * obj) list) =
            use command = connection.CreateCommand()
            command.Transaction <- transaction
            command.CommandText <- sql

            for name, value in parameters do
                Rows.parameter command name value

            let value = command.ExecuteScalar()

            if isNull value || Convert.IsDBNull value then
                None
            else
                Some(revision (Convert.ToInt64 value))

        match target with
        | ContextCurrentRef.State CurrentStateRef.Profile ->
            scalar "SELECT revision FROM profile WHERE singleton = 1;" []
        | ContextCurrentRef.State(CurrentStateRef.Goal id) ->
            scalar "SELECT revision FROM goals WHERE goal_id = @id;" [ "@id", box (GoalId.toText id) ]
        | ContextCurrentRef.State(CurrentStateRef.Memory id) ->
            scalar "SELECT revision FROM memories WHERE memory_id = @id;" [ "@id", box (MemoryItemId.toText id) ]
        | ContextCurrentRef.State(CurrentStateRef.History id) ->
            scalar "SELECT revision FROM history WHERE history_id = @id;" [ "@id", box (HistoryId.toText id) ]
        | ContextCurrentRef.Thread id ->
            scalar "SELECT revision FROM threads WHERE thread_id = @id;" [ "@id", box (ThreadId.toText id) ]
        | ContextCurrentRef.Capabilities _
        | ContextCurrentRef.Required _ ->
            let kind, identity = currentInputKey target

            scalar
                "SELECT revision FROM current_inputs WHERE target_kind = @kind AND target_identity = @identity;"
                [ "@kind", box kind; "@identity", box identity ]
