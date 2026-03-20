using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Services.Protocols;
using Blackbaud.AppFx.WebAPI;
using Blackbaud.AppFx.WebAPI.ServiceProxy;

namespace InfinityAuthWebApiBasicTest
{
    class Program
    {
        static StreamWriter _log;

        static int Main(string[] args)
        {
            var logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, $"auth-test-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            _log = new StreamWriter(logPath, append: true) { AutoFlush = true };

            try
            {
                var settings = LoadSettings();

                Log("════════════════════════════════════════════════════════════════");
                Log("InfinityAuthWebApiBasicTest — Basic Auth (Header Injection)");
                Log("════════════════════════════════════════════════════════════════");
                Log($"URL:      {settings.ServiceUrl}");
                Log($"Database: {settings.Database}");
                Log($"User:     {FormatUser(settings)}");
                Log($"Auth:     Basic (via GetWebRequest override)");
                Log($"Log:      {logPath}");
                Log("");

                // Get public IP (like ipchicken)
                var publicIp = GetPublicIp();
                Log($"Public IP:  {publicIp}");
                Log($"Local IPs:  {GetLocalIps()}");
                Log("");

                const int iterations = 10;
                const int delaySeconds = 5;
                int passes = 0;
                int failures = 0;

                Log($"Running {iterations} iterations with {delaySeconds}s delay between each");
                Log("────────────────────────────────────────────────────────────────");
                Log("");

                for (int i = 1; i <= iterations; i++)
                {
                    Log($"── Iteration {i}/{iterations} ──");

                    var provider = CreateProvider(settings);
                    var sw = Stopwatch.StartNew();

                    try
                    {
                        Log($"  >> GetAvailableREDatabases");

                        var req = provider.CreateRequest<GetAvailableREDatabasesRequest>();
                        var reply = provider.Service.GetAvailableREDatabases(req);
                        sw.Stop();

                        if (reply.Databases == null || reply.Databases.Length == 0)
                        {
                            Log($"  << 200 OK — no databases returned ({sw.ElapsedMilliseconds}ms)", ConsoleColor.Yellow);
                        }
                        else
                        {
                            Log($"  << 200 OK — {reply.Databases.Length} database(s) ({sw.ElapsedMilliseconds}ms)", ConsoleColor.Green);
                            foreach (var db in reply.Databases)
                                Log($"     {db}");
                        }
                        passes++;
                    }
                    catch (SoapException soapEx)
                    {
                        sw.Stop();
                        Log($"  << SOAP ERROR ({sw.ElapsedMilliseconds}ms): {soapEx.Message}", ConsoleColor.Red);
                        failures++;
                    }
                    catch (WebException webEx)
                    {
                        sw.Stop();
                        if (webEx.Response is HttpWebResponse resp)
                        {
                            Log($"  << HTTP {(int)resp.StatusCode} {resp.StatusDescription} ({sw.ElapsedMilliseconds}ms)", ConsoleColor.Red);

                            // Log response headers
                            foreach (string header in resp.Headers)
                                Log($"     {header}: {resp.Headers[header]}");
                        }
                        else
                        {
                            Log($"  << WebException ({sw.ElapsedMilliseconds}ms): {webEx.Message}", ConsoleColor.Red);
                        }
                        failures++;
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        Log($"  << EXCEPTION ({sw.ElapsedMilliseconds}ms): {ex.GetType().Name}: {ex.Message}", ConsoleColor.Red);
                        failures++;
                    }

                    Log("");

                    if (i < iterations)
                    {
                        Log($"  Waiting {delaySeconds}s...");
                        Thread.Sleep(delaySeconds * 1000);
                    }
                }

                // Summary
                Log("════════════════════════════════════════════════════════════════");
                Log("SUMMARY");
                Log("════════════════════════════════════════════════════════════════");
                Log($"  Passes:   {passes}/{iterations}");
                Log($"  Failures: {failures}/{iterations}");
                Log($"  Result:   {(failures == 0 ? "ALL PASSED" : $"{failures} FAILED")}");
                Log("");

                return failures > 0 ? 1 : 0;
            }
            finally
            {
                _log?.Dispose();
            }
        }

        static void Log(string message, ConsoleColor? color = null)
        {
            var timestamped = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";

            // Write to log file
            _log.WriteLine(timestamped);

            // Write to console (with optional color)
            if (color.HasValue)
                Console.ForegroundColor = color.Value;
            Console.WriteLine(timestamped);
            if (color.HasValue)
                Console.ResetColor();
        }

        static string GetPublicIp()
        {
            try
            {
                using (var client = new WebClient())
                {
                    var ip = client.DownloadString("https://api.ipify.org").Trim();
                    return ip;
                }
            }
            catch (Exception ex)
            {
                return $"(unable to determine: {ex.Message})";
            }
        }

        static string GetLocalIps()
        {
            try
            {
                var host = Dns.GetHostEntry(Dns.GetHostName());
                var ips = new System.Collections.Generic.List<string>();
                foreach (var addr in host.AddressList)
                {
                    if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        ips.Add(addr.ToString());
                }
                return ips.Count > 0 ? string.Join(", ", ips) : "(none)";
            }
            catch
            {
                return "(unable to determine)";
            }
        }

        static Settings LoadSettings()
        {
            var configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            if (!File.Exists(configPath))
            {
                Console.WriteLine($"Missing: {configPath}");
                Environment.Exit(1);
            }

            var json = File.ReadAllText(configPath);
            return new Settings(json);
        }

        static AppFxWebServiceProvider CreateProvider(Settings settings)
        {
            var provider = new AppFxWebServiceProvider();
            provider.Url = settings.ServiceUrl;
            provider.Database = settings.Database;
            provider.ApplicationName = "InfinityAuthWebApiBasicTest";

            // FIX: Force a Basic Authorization header on every outgoing SOAP request.
            //
            // WHY THIS IS NEEDED:
            //
            // 1. NTLM is broken through App Gateway v2:
            //    NTLM requires a 3-leg handshake (Type 1 → Type 2 → Type 3) on the
            //    SAME TCP connection. App Gateway v2 sends "Connection: close" after
            //    each response, breaking the handshake. SoapHttpClientProtocol (the
            //    base of AppFxWebService) does not retry, so every call gets 401.
            //
            // 2. CredentialCache with "Basic" doesn't work either:
            //    SoapHttpClientProtocol follows the HTTP challenge/response protocol:
            //    it sends the first request WITHOUT credentials, waits for a 401 with
            //    WWW-Authenticate, then checks the CredentialCache for a matching scheme.
            //    But the server only advertises "Negotiate, NTLM" — NOT "Basic" — in
            //    WWW-Authenticate, even though IIS's CustomBasicAuthenticationModule
            //    DOES accept Basic auth. Since the scheme doesn't match, the client
            //    never sends the Basic credentials.
            //
            // 3. The solution — inject the Authorization header directly:
            //    We subclass AppFxWebService to override GetWebRequest() and add the
            //    Basic auth header to every outgoing request. This bypasses both the
            //    NTLM handshake AND the challenge/response negotiation. The header is
            //    sent on the first request, CustomBasicAuthenticationModule accepts it,
            //    and authentication succeeds in a single roundtrip — no multi-leg
            //    handshake for the gateway to break.
            //
            // HOW IT WORKS:
            //    AppFxWebService extends SoapHttpClientProtocol, which has a virtual
            //    GetWebRequest(Uri) method called before every SOAP call. We subclass
            //    AppFxWebService as BasicAuthAppFxWebService, override GetWebRequest
            //    to inject "Authorization: Basic <base64>" into the request headers,
            //    then swap it into the provider via reflection on the private _service
            //    field.
            //
            // CUSTOMER CODE CHANGE:
            //    Replace:  _service.Credentials = new NetworkCredential(UID, PWD, "");
            //    With:     (see BasicAuthAppFxWebService class below and the reflection
            //              swap pattern used here)

            // Build the Basic auth header value
            var username = string.IsNullOrEmpty(settings.Domain)
                ? settings.Username
                : $"{settings.Domain}\\{settings.Username}";
            var basicHeaderValue = "Basic " + Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{username}:{settings.Password}"));

            // Access the provider's Service property to trigger internal initialization,
            // then replace the private _service field with our subclass
            var originalService = provider.Service;
            var basicService = new BasicAuthAppFxWebService(basicHeaderValue);

            // Copy the configuration from the original service to our subclass
            basicService.Url = originalService.Url;
            basicService.Timeout = originalService.Timeout;
            basicService.ResponseErrorHeaderValue = originalService.ResponseErrorHeaderValue;

            // Swap the private _service field via reflection
            var serviceField = typeof(AppFxWebServiceProvider)
                .GetField("_service", BindingFlags.NonPublic | BindingFlags.Instance);
            serviceField.SetValue(provider, basicService);

            return provider;
        }

        static string FormatUser(Settings settings)
        {
            return string.IsNullOrEmpty(settings.Domain)
                ? settings.Username
                : $"{settings.Domain}\\{settings.Username}";
        }
    }

    /// <summary>
    /// Subclass of AppFxWebService that injects a Basic Authorization header
    /// on every outgoing SOAP request, bypassing the NTLM handshake that
    /// App Gateway v2 breaks.
    ///
    /// AppFxWebService extends SoapHttpClientProtocol, which calls the virtual
    /// GetWebRequest(Uri) method before each SOAP call. We override it to add
    /// the pre-built "Authorization: Basic ..." header directly, so credentials
    /// are sent on the FIRST request — no challenge/response negotiation needed.
    /// </summary>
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
            // Inject Basic auth header directly — bypasses CredentialCache negotiation
            request.Headers["Authorization"] = _authHeaderValue;
            return request;
        }
    }

    /// <summary>
    /// Minimal JSON settings reader — avoids Newtonsoft dependency.
    /// </summary>
    class Settings
    {
        public string ServiceUrl { get; }
        public string Database { get; }
        public string Username { get; }
        public string Password { get; }
        public string Domain { get; }

        public Settings(string json)
        {
            ServiceUrl = Extract(json, "ServiceUrl");
            Database = Extract(json, "Database");
            Username = Extract(json, "Username");
            Password = Extract(json, "Password");
            Domain = Extract(json, "Domain");
        }

        static string Extract(string json, string key)
        {
            var search = $"\"{key}\"";
            var idx = json.IndexOf(search, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "";

            var colonIdx = json.IndexOf(':', idx + search.Length);
            if (colonIdx < 0) return "";

            var quoteStart = json.IndexOf('"', colonIdx + 1);
            if (quoteStart < 0) return "";

            var quoteEnd = json.IndexOf('"', quoteStart + 1);
            if (quoteEnd < 0) return "";

            return json.Substring(quoteStart + 1, quoteEnd - quoteStart - 1);
        }
    }
}
