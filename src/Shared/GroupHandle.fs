namespace Galatea

open System

module internal GroupHandle =
    let isValid (value: string) =
        not (String.IsNullOrEmpty value)
        && System.Text.RegularExpressions.Regex.IsMatch(value, @"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\z")
        && not (String.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
