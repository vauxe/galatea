namespace Galatea

open System.Threading

module internal Sync =
    let inline withLock (gate: Lock) ([<InlineIfLambda>] action: unit -> 'T) =
        gate.Enter()

        try
            action ()
        finally
            gate.Exit()
