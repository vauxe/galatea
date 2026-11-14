namespace Galatea.App

/// Model adapters for tests. A scope with no idle connections retains nothing after a request.
module ProviderFixture =
    let create limits resolve configuration =
        (new ProviderFactory.Scope(ChatGptAuth.createSource, 0)).Create limits resolve configuration
        |> Result.defaultWith Expecto.Tests.failtest

    let family limits resolve configuration =
        (new ProviderFactory.Scope(ChatGptAuth.createSource, 0)).Family limits resolve configuration
        |> Result.defaultWith Expecto.Tests.failtest
