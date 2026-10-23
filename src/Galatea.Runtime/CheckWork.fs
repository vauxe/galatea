namespace Galatea.Runtime

open Galatea.Core
open StoreRecords

module internal CheckWork =
    type BoundCheck =
        { id: CallId
          request: ToolRequest
          fingerprint: string
          policy: ReplayPolicy
          key: string option }

    // Binding can fail after configuration changes. Prepare every binding before admitting work.
    let bind id name bindTool =
        let request =
            { name = "check"
              arguments =
                ExactText.tryCreate 4096L (System.Text.Json.JsonSerializer.Serialize {| name = name |})
                |> Database.require }

        let fingerprint, policy, key = bindTool id request |> Dispatch.require

        { id = id
          request = request
          fingerprint = fingerprint
          policy = policy
          key = key }

    let admitBound transaction session (parent: Call) (check: BoundCheck) =
        let call =
            { id = check.id
              session = session
              position = nextPosition transaction
              parent = Some parent.id
              target = CallTarget.Tool(check.request, None)
              binding = effectiveSessionIn transaction session |> Option.get |> _.binding
              adapterFingerprint = check.fingerprint
              replayPolicy = check.policy
              exclusionKey = check.key }

        appendCall transaction call
        call, "admitted"

    let admit transaction session (parent: Call) identity (requiredChecks: Set<string>) allowNew bindTool =
        let binding = effectiveSessionIn transaction session |> Option.get |> _.binding

        requiredChecks
        |> Set.toList
        |> List.choose (fun name ->
            let id = CallId.derive (identity @ [ name ]) |> Database.require

            match
                query
                    transaction
                    "SELECT payload, state FROM calls WHERE id = @id;"
                    [ "@id", box (CallId.toText id) ]
                    (fun reader -> Serialization.decode<Call> (reader.GetFieldValue<byte[]> 0), reader.GetString 1)
                |> List.tryHead
            with
            | Some existing -> Some existing
            | None when not allowNew -> None
            | None ->
                if not (Set.contains "check" binding.tools) then
                    Dispatch.reject "This Session does not grant the check tool."

                bind id name bindTool |> admitBound transaction session parent |> Some)
