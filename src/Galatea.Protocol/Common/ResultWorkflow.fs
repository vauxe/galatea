namespace Galatea.App.Common

open System

/// Sequential validation with short-circuiting and ordinary exception/disposal semantics.
module internal ResultWorkflow =
    type ResultBuilder() =
        member _.Return value = Ok value
        member _.ReturnFrom value = value
        member _.Bind(value, next) = Result.bind next value
        member _.Zero() = Ok()
        member _.Delay body = body
        member _.Run body = body ()
        member _.Combine(value, next) = Result.bind next value

        member _.TryWith(body, handler) =
            try
                body ()
            // boundary: Computation-expression TryWith forwards exceptions to the caller-supplied handler.
            with failure ->
                handler failure

        member _.TryFinally(body, cleanup) =
            try
                body ()
            finally
                cleanup ()

        member this.Using(resource: #IDisposable, body) =
            this.TryFinally(
                (fun () -> body resource),
                fun () ->
                    if not (obj.ReferenceEquals(resource, (null: objnull))) then
                        resource.Dispose()
            )

        member _.While(guard, body) =
            let mutable outcome = Ok()

            while Result.isOk outcome && guard () do
                outcome <- body ()

            outcome

        member this.For(values: seq<_>, body) =
            this.Using(
                values.GetEnumerator(),
                fun iterator -> this.While(iterator.MoveNext, fun () -> body iterator.Current)
            )

    let result = ResultBuilder()

    let check condition detail =
        if condition then Ok() else Error detail

    let ofOption detail =
        function
        | Some value -> Ok value
        | None -> Error detail

    let traverse action values =
        let rec collect reversed =
            function
            | [] -> Ok(List.rev reversed)
            | value :: rest ->
                match action value with
                | Ok value -> collect (value :: reversed) rest
                | Error error -> Error error

        collect [] values

    let traverseOption action =
        function
        | Some value -> action value |> Result.map Some
        | None -> Ok None
