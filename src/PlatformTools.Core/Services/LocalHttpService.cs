using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using PlatformTools.App.Models;

namespace PlatformTools.App.Services;

// A service host, not a web application. All served content belongs to the selected root.
internal sealed class LocalHttpService : IAsyncDisposable
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private WebApplication? _app;
    private X509Certificate2? _certificate;
    public bool IsRunning => _app is not null;

    public async Task StartAsync(PublishedServiceDefinition definition, CancellationToken cancellationToken)
    {
        if (_app is not null) throw new InvalidOperationException("Local service is already running.");
        definition = definition.NormalizeAndValidate([]);
        if (!definition.HasBuiltInService) throw new ArgumentException("A built-in service is required.");
        if (definition.SharedDirectory.Length > 0) SharedFileAccess.ValidateRoot(definition.SharedDirectory);
        X509Certificate2? certificate = null;
        WebApplication? app = null;
        try
        {
            if (definition.LocalServiceKind == "https")
            {
                // Schannel cannot serve TLS with the ephemeral key produced by PEM import.
                // Reimport on Windows; disposal releases the temporary key container.
                if (OperatingSystem.IsWindows())
                {
                    using var pem = X509Certificate2.CreateFromPemFile(definition.CertificatePath, definition.PrivateKeyPath);
                    var pfx = pem.Export(X509ContentType.Pkcs12);
                    try { certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet); }
                    finally { CryptographicOperations.ZeroMemory(pfx); }
                }
                else certificate = X509Certificate2.CreateFromPemFile(definition.CertificatePath, definition.PrivateKeyPath);
            }
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, new Uri(definition.LocalAddress).Port, listen =>
                {
                    if (certificate is not null) listen.UseHttps(certificate);
                });
                options.Limits.MaxRequestBodySize = 0;
                options.Limits.MaxConcurrentConnections = 128;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            });
            app = builder.Build();
            app.Run(context => HandleAsync(context, definition));
            // Await Kestrel's binding result. A 404 at / is not a service startup failure.
            await app.StartAsync(cancellationToken);
            _certificate = certificate;
            _app = app;
        }
        catch
        {
            try { if (app is not null) await app.DisposeAsync(); }
            finally { certificate?.Dispose(); }
            throw;
        }
    }

    private static async Task HandleAsync(HttpContext context, PublishedServiceDefinition definition)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = 405;
            context.Response.Headers.Allow = "GET, HEAD";
            return;
        }
        try
        {
            var segments = SharedFileAccess.RequestSegments(context.Request);
            if (definition.SharedDirectory.Length == 0)
            {
                context.Response.StatusCode = segments.Length == 0 ? 204 : 404;
                return;
            }
            var path = SharedFileAccess.Resolve(definition.SharedDirectory, segments);
            if (Directory.Exists(path))
            {
                // Preserve relative asset URLs when requesting /directory without a trailing slash.
                if (!context.Request.Path.Value!.EndsWith('/'))
                {
                    context.Response.StatusCode = 308;
                    context.Response.Headers.Location = SharedFileAccess.Url(segments) + context.Request.QueryString;
                    return;
                }
                path = SharedFileAccess.Resolve(definition.SharedDirectory, [.. segments, "index.html"]);
            }
            if (!File.Exists(path)) { context.Response.StatusCode = 404; return; }
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            var modified = File.GetLastWriteTimeUtc(path);
            var tag = new EntityTagHeaderValue($"\"{stream.Length:x}-{modified.Ticks:x}\"");
            if (!ContentTypes.TryGetContentType(path, out var contentType)) contentType = "application/octet-stream";
            // No generated HTML, upload handler, attachment disposition, or site-specific CSP.
            await Results.Stream(stream, contentType, lastModified: modified, entityTag: tag,
                enableRangeProcessing: true).ExecuteAsync(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!context.Response.HasStarted) context.Response.StatusCode = 404;
            else context.Abort();
        }
    }

    public async ValueTask DisposeAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is null) return;
        try { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await app.StopAsync(timeout.Token); }
        finally
        {
            try { await app.DisposeAsync(); }
            finally { Interlocked.Exchange(ref _certificate, null)?.Dispose(); }
        }
    }
}
