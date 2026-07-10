namespace Galatea.Runtime

open Galatea.Core

module Persistence =

    let recover dir genesis =
        let mutable current = genesis ()
        let mutable head = SemanticSeq 0L
        let history = Store.readSemanticAfter dir (SemanticSeq 0L)

        for record in history do
            if Decide.absorbs current record.event then
                failwithf "semantic event at %A is invalid for the recovered state" record.sequence

            let state', _ = Decide.decide current record.event

            if state'.head <> record.sequence then
                failwithf "semantic event sequence %A does not match folded head %A" record.sequence state'.head

            current <- state'
            head <- record.sequence

        let snapshot =
            try
                Store.readSnapshot dir
            with _ ->
                None

        if snapshot <> Some { watermark = head; state = current } then
            Store.writeRecoverySnapshot dir head current

        head, current
