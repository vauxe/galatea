namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type QuestionModel =
    | Private of question: QuestionSnapshot option * selected: string option
    | Group of (string * string) option

module QuestionModel =
    let refresh current incoming =
        match current, incoming with
        | QuestionModel.Private(Some previous, selected), QuestionModel.Private(Some next, _) when previous.id = next.id ->
            QuestionModel.Private(Some next, selected)
        | _ -> incoming

    let select row =
        function
        | QuestionModel.Private(question, _) -> QuestionModel.Private(question, Some row)
        | group -> group

    let answerKey id = "question:entry:answer:" + id
