# InfinityAuthWebApiBasicTest

Demonstrates the fix for NTLM authentication failures when using the `Blackbaud.AppFx.WebAPI` library through Azure App Gateway v2.

## The Fix

Subclass `AppFxWebService` and override `GetWebRequest()` to inject a `Basic` Authorization header directly on every outgoing SOAP request. This bypasses two problems:

1. **NTLM handshake broken by App Gateway v2** — NTLM requires a 3-leg handshake on the same TCP connection. App Gateway v2 sends `Connection: close` after each response, so `SoapHttpClientProtocol` can never complete the handshake. Basic auth is a single roundtrip with no handshake to break.

2. **CredentialCache with "Basic" doesn't work** — `SoapHttpClientProtocol` follows the HTTP challenge/response protocol: it sends the first request without credentials, gets a 401, then checks the `CredentialCache` for a scheme that matches the server's `WWW-Authenticate` header. But the server only advertises `Negotiate, NTLM` — not `Basic` — even though IIS's `CustomBasicAuthenticationModule` does accept Basic auth. Since the scheme doesn't match, the client never sends credentials.

The solution injects the `Authorization: Basic <base64>` header directly via `GetWebRequest()`, so credentials are sent on the first request. No challenge/response negotiation needed.

## How It Works

```csharp
// Subclass AppFxWebService to inject Basic auth on every request
class BasicAuthAppFxWebService : AppFxWebService
{
    private readonly string _authHeaderValue;

    public BasicAuthAppFxWebService(string authHeaderValue)
    {
        _authHeaderValue = authHeaderValue;
    }

    protected override WebRequest GetWebRequest(Uri uri)
    {
        var request = base.GetWebRequest(uri);
        request.Headers["Authorization"] = _authHeaderValue;
        return request;
    }
}
```

The subclass is swapped into `AppFxWebServiceProvider` via reflection on the private `_service` field, since the provider doesn't expose a factory hook:

```csharp
var originalService = provider.Service;
var basicService = new BasicAuthAppFxWebService(basicHeaderValue);
basicService.Url = originalService.Url;
basicService.Timeout = originalService.Timeout;
basicService.ResponseErrorHeaderValue = originalService.ResponseErrorHeaderValue;

var serviceField = typeof(AppFxWebServiceProvider)
    .GetField("_service", BindingFlags.NonPublic | BindingFlags.Instance);
serviceField.SetValue(provider, basicService);
```

## What This App Does

- Calls `GetAvailableREDatabases` via the WebAPI library using the Basic auth header injection fix
- Runs 10 iterations with 5-second delays between each
- Logs timestamps, public IP, local IPs, response status, and response headers to both console and a timestamped log file

## Expected Result

All 10 iterations return **200 OK** through App Gateway v2.

Typical latency: ~5s for the first two requests (cold), ~1.1s for subsequent requests on the reused connection.

## Configuration

Edit `appsettings.json`:

```json
{
  "ServiceUrl": "https://crm5740s29.sky.blackbaud.com/5740S29/appfxwebservice.asmx",
  "Database": "5740S29",
  "Username": "...",
  "Password": "...",
  "Domain": "s29"
}
```

## Build & Run

```
MSBuild InfinityAuthWebApiBasicTest.csproj -t:Build -p:Configuration=Debug
bin\Debug\InfinityAuthWebApiBasicTest.exe
```

Log files are written to `bin\Debug\auth-test-YYYYMMDD-HHmmss.log`.

## Customer Code Change Summary

Replace:
```csharp
_service.Credentials = new NetworkCredential(UID, PWD, "");
```

With:
1. Create the `BasicAuthAppFxWebService` subclass (shown above)
2. Build the Basic auth header: `"Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{domain}\\{user}:{password}"))`
3. Swap the service into the provider via reflection (shown above)
4. Remove the old `NetworkCredential` / `CredentialCache` setup
