namespace Galatea.Agent

open System.Text.Json

[<RequireQualifiedAccess>]
type internal GroupCall =
    | Post of string * string list * GroupOrder * bool
    | Read of int64 * int64 list option * int

module internal GroupToolArguments =
    let parse name arguments =
        let decode (root: JsonElement) =
            let fields = root.EnumerateObject() |> Seq.map _.Name |> List.ofSeq

            let only allowed =
                fields.Length = (List.distinct fields).Length
                && List.forall (fun f -> List.contains f allowed) fields

            let field = ToolArguments.text root

            let get (key: string) =
                match root.TryGetProperty key with
                | true, v -> Some v
                | _ -> None

            let number (v: JsonElement) =
                match v.ValueKind with
                | JsonValueKind.Number ->
                    match v.TryGetInt64() with
                    | true, n when n >= 0L -> Some n
                    | _ -> None
                | _ -> None

            let vector parse (v: JsonElement) =
                if v.ValueKind <> JsonValueKind.Array then
                    None
                else
                    let xs = v.EnumerateArray() |> Seq.choose parse |> List.ofSeq
                    if xs.Length = v.GetArrayLength() then Some xs else None

            let optional key parse fallback =
                match get key with
                | None -> Some fallback
                | Some v -> parse v

            let invalid = Error $"Invalid %s{name} arguments."

            match name with
            | BuiltInTool.GroupPost when only [ "message"; "wake"; "order"; "wait" ] ->
                let order =
                    optional
                        "order"
                        (ToolArguments.tryText
                         >> Option.bind (function
                             | "parallel" -> Some GroupOrder.Parallel
                             | "serial" -> Some GroupOrder.Serial
                             | _ -> None))
                        GroupOrder.Parallel

                let wait = ToolArguments.optionalBool root "wait" false

                match field "message", optional "wake" (vector ToolArguments.tryText) [], order, wait with
                | Some message, Some names, Some order, Some wait -> Ok(GroupCall.Post(message, names, order, wait))
                | _ -> invalid
            | BuiltInTool.GroupRead when only [ "after"; "seqs"; "limit" ] ->
                match
                    optional "after" number 0L,
                    optional "seqs" (vector number >> Option.map Some) None,
                    optional "limit" number 64L
                with
                | Some after, Some seqs, Some limit when limit > 0L ->
                    Ok(GroupCall.Read(after, seqs, int (min 1000L limit)))
                | _ -> invalid
            | _ -> invalid

        ToolArguments.parse name decode arguments
