// Keep the static abstract declaration separate from Fantomas 7.0.6 generic-expression parsing.
#nowarn "3535"

namespace Galatea.App.Common

/// A protocol value that is written as its `key` text.
type IWireValue<'T> =
    abstract key: string
    static abstract parse: string -> Result<'T, string>
