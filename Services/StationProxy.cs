using System.Net;
using System.Runtime.InteropServices;

namespace QuakeO.Services;

// HttpClient.DefaultProxy honors the user's Windows/macOS proxy and proxy
// environment variables. On Linux it only reads the environment. Ask the
// desktop's GIO resolver when no environment proxy policy is configured.
internal sealed class StationProxy : IWebProxy
{
    private readonly Dictionary<string, Uri?> _routes = [];
    public ICredentials? Credentials { get; set; }

    internal static IWebProxy SystemProxy()
    {
        if (!OperatingSystem.IsLinux() ||
            new[] { "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "https_proxy", "all_proxy", "no_proxy" }
                .Any(key => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key))))
            return HttpClient.DefaultProxy;
        return new StationProxy();
    }

    public bool IsBypassed(Uri host) => GetProxy(host) is null;

    public Uri? GetProxy(Uri destination)
    {
        // Only two hosts. Avoid a synchronous desktop lookup for every frame.
        lock (_routes)
        {
            if (!_routes.TryGetValue(destination.Authority, out var route))
                _routes[destination.Authority] = route = Resolve(destination);
            return route;
        }
    }

    private static Uri? Resolve(Uri destination)
    {
        try
        {
            var proxies = g_proxy_resolver_lookup(g_proxy_resolver_get_default(), destination.AbsoluteUri, 0, 0);
            if (proxies == 0)
                throw new HttpRequestException(Strings.ProxyQuery);
            try
            {
                var value = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(proxies));
                if (value == "direct://")
                    return null;
                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
                    throw new HttpRequestException(Strings.ProxyAddress);
                return uri.Scheme == "socks" ? new UriBuilder(uri) { Scheme = "socks5" }.Uri : uri;
            }
            finally
            {
                g_strfreev(proxies);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return HttpClient.DefaultProxy.GetProxy(destination);
        }
    }

    [DllImport("libgio-2.0.so.0")]
    private static extern nint g_proxy_resolver_get_default();

    [DllImport("libgio-2.0.so.0")]
    private static extern nint g_proxy_resolver_lookup(nint resolver,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string uri, nint cancellable, nint error);

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_strfreev(nint strArray);
}
