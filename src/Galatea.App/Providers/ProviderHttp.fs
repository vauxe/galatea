namespace Galatea.App.Providers

open System
open System.Net.Http
open System.Threading.Tasks

module ProviderHttp =

    // Provider POSTs do not legitimately redirect. Following a 3xx could forward the request body and custom
    // authorization headers to another origin. Automatic response decompression matches ordinary HTTP clients.
    let internal http =
        new HttpClient(
            new SocketsHttpHandler(
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = Net.DecompressionMethods.All
            ),
            Timeout = Threading.Timeout.InfiniteTimeSpan
        )

    /// Produces the headers for one provider request, including any credential refresh.
    type RequestAuthorizer = Threading.CancellationToken -> Task<(string * string) list>
