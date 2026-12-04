namespace Galatea.Tui

open Galatea.Protocol

[<RequireQualifiedAccess>]
type QuestionModel =
    | Private of QuestionSnapshot option
    | Group of (string * string) option

module QuestionModel =
    let answerKey id = "question:entry:answer:" + id
