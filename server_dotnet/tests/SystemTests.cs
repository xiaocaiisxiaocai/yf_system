using System.Net;
using Microsoft.AspNetCore.Http;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Tests;

public class SystemTests
{
    [Fact]
    public void BusinessStorageCannotBeUnderPublicApplicationFiles()
    {
        var app = Path.Combine(Path.GetTempPath(), "yf_location_test", "app");
        var options = new AppOptions { StorageRoot = Path.Combine(app, "wwwroot", "uploads") };
        Assert.Throws<InvalidOperationException>(() => options.ValidateStorageLocation(app));
        options.StorageRoot = Path.Combine(Path.GetTempPath(), "yf_location_test", "storage");
        options.ValidateStorageLocation(app);
    }

    [Theory]
    [InlineData("upload.chunk_size", "0")]
    [InlineData("upload.max_file_size", "21474836481")]
    [InlineData("storage.warn_percent", "100")]
    [InlineData("storage.warn_percent", "85")]
    [InlineData(" STORAGE.WARN_PERCENT ", "85")]
    [InlineData("notify.enabled", "yes")]
    [InlineData("notify.internal.enabled", "yes")]
    [InlineData("upload.allowed_exts", "pdf,../exe")]
    [InlineData("upload.allowed_exts", "pdf,xlsx")]
    [InlineData("upload.allowed_exts", "stpx,steps")]
    [InlineData("upload.allowed_exts", "pdf,step,zip")]
    [InlineData("security.management_lock", "anything")]
    [InlineData("SECURITY.MANAGEMENT_LOCK", "anything")]
    [InlineData(" security.management_lock ", "anything")]
    [InlineData("security.management_lóck", "anything")]
    [InlineData("UPLOAD.CHUNK_SIZE", "0")]
    public void UnsafeConfigValuesAreRejected(string key, string value)
        => Assert.Throws<ApiException>(() => SystemService.NormalizeConfig(key, value));

    [Fact]
    public void ExtensionsAreNormalizedAndDeduplicated()
        => Assert.Equal("jpg,pdf,stp,xlsx", SystemService.NormalizeConfig("upload.allowed_exts", " PDF,jpg,pdf,STP,XLSX "));

    [Fact]
    public void CadExportExtensionsMayContainUnderscores()
    {
        Assert.Equal("sldprt,step,x_b,x_t,xlsx", SystemService.NormalizeConfig("upload.allowed_exts", "step,xlsx,X_T,x_b,SLDPRT"));
        Assert.Throws<ApiException>(() => SystemService.NormalizeConfig("upload.allowed_exts", "step,xlsx,x-t"));
        Assert.Throws<ApiException>(() => SystemService.NormalizeConfig("upload.allowed_exts", "step,xlsx,x.t"));
    }

    [Fact]
    public void ArchiveSatisfiesTheModelMaterialExtension()
        => Assert.Equal("7z,xls", SystemService.NormalizeConfig("upload.allowed_exts", "xls,7z"));

    [Theory]
    [InlineData("notify.enabled")]
    [InlineData("notify.internal.enabled")]
    [InlineData("notify.supplier.enabled")]
    [InlineData("notify.event.message_created")]
    [InlineData("notify.event.file_uploaded")]
    [InlineData("notify.event.project_started")]
    [InlineData("notify.event.project_terminated")]
    [InlineData("notify.event.project_restarted")]
    [InlineData("notify.event.project_reopened")]
    [InlineData("notify.event.project_due_soon")]
    [InlineData("notify.event.project_overdue")]
    [InlineData("notify.due.internal.enabled")]
    [InlineData("notify.due.supplier.enabled")]
    [InlineData("notify.event.project_material_reviewed")]
    public void NotificationConfigValuesAreCanonicalBooleans(string key)
    {
        Assert.Equal("true", SystemService.NormalizeConfig(key, "1"));
        Assert.Equal("false", SystemService.NormalizeConfig(key, "0"));
        Assert.Equal("true", SystemService.NormalizeConfig(key, "TrUe"));
        Assert.Equal("false", SystemService.NormalizeConfig(key, "false"));
    }

    [Fact]
    public void DueRemindDaysMustBeBetweenOneAndThirty()
    {
        Assert.Equal("7", SystemService.NormalizeConfig("notify.due.remind_days_before", " 07 "));
        Assert.Throws<ApiException>(() => SystemService.NormalizeConfig("notify.due.remind_days_before", "0"));
        Assert.Throws<ApiException>(() => SystemService.NormalizeConfig("notify.due.remind_days_before", "31"));
        Assert.Throws<ApiException>(() => SystemService.NormalizeConfig("notify.due.remind_days_before", "true"));
    }

    [Fact]
    public async Task UnknownAuditCategoryDoesNotFailOpenToAllLogs()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?category=UNKNOWN");
        var service = new SystemService(null!, new AuditService([]));

        var error = await Assert.ThrowsAsync<ApiException>(() =>
            service.ListLogsAsync(context.Request, TestContext.Current.CancellationToken));

        Assert.Equal(400, error.Status);
        Assert.Equal("日志分类参数无效", error.Message);
    }

    [Fact]
    public void ForwardedAddressIsTrustedOnlyFromExplicitLoopbackProxy()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        var options = new AppOptions { TrustLoopbackProxy = true };
        Assert.Equal("192.0.2.10", ClientIp.Resolve(context, options));
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.Equal("203.0.113.7", ClientIp.Resolve(context, options));
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7, 198.51.100.8";
        Assert.Equal("127.0.0.1", ClientIp.Resolve(context, options));
    }

    [Theory]
    [InlineData("127.0.0.1", "203.0.113.7", "127.0.0.1")]
    [InlineData("::1", "203.0.113.7", "::1")]
    [InlineData("::ffff:127.0.0.1", "203.0.113.7", "::ffff:127.0.0.1")]
    [InlineData("192.0.2.10", "203.0.113.7", "192.0.2.10")]
    public void ForwardedAddressIsIgnoredWhenLoopbackProxyIsNotTrusted(string peer, string forwarded, string expected)
    {
        var context = ContextFor(peer, forwarded);

        Assert.Equal(expected, ClientIp.Resolve(context, new AppOptions { TrustLoopbackProxy = false }));
    }

    [Theory]
    [InlineData("127.0.0.1", "203.0.113.7", "203.0.113.7")]
    [InlineData("::1", "203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:127.0.0.1", "203.0.113.7", "203.0.113.7")]
    [InlineData("127.0.0.1", "2001:db8::7", "2001:db8::7")]
    [InlineData("::1", "2001:db8::7", "2001:db8::7")]
    public void LoopbackProxyForwardsAValidCanonicalAddress(string peer, string forwarded, string expected)
    {
        var context = ContextFor(peer, forwarded);

        Assert.Equal(expected, ClientIp.Resolve(context, new AppOptions { TrustLoopbackProxy = true }));
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("999.1.1.1")]
    [InlineData("203.0.113.7:8080")]
    [InlineData("203.0.113.7, 198.51.100.8")]
    [InlineData("203.000.113.007")]
    [InlineData("2001:DB8::7")]
    [InlineData(" 203.0.113.7")]
    [InlineData("")]
    public void InvalidOrNonCanonicalForwardedValueFallsBackToThePeerAddress(string forwarded)
    {
        var context = ContextFor("127.0.0.1", forwarded);

        Assert.Equal("127.0.0.1", ClientIp.Resolve(context, new AppOptions { TrustLoopbackProxy = true }));
    }

    [Fact]
    public void MultipleForwardedForHeadersAreNotTrusted()
    {
        var context = ContextFor("127.0.0.1", null);
        context.Request.Headers["X-Forwarded-For"] = new[] { "203.0.113.7", "198.51.100.8" };

        Assert.Equal("127.0.0.1", ClientIp.Resolve(context, new AppOptions { TrustLoopbackProxy = true }));
    }

    [Fact]
    public void MissingForwardedHeaderOrUnknownPeerFallsBackSafely()
    {
        var options = new AppOptions { TrustLoopbackProxy = true };
        Assert.Equal("127.0.0.1", ClientIp.Resolve(ContextFor("127.0.0.1", null), options));

        var noPeer = new DefaultHttpContext();
        noPeer.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        Assert.Equal("unknown", ClientIp.Resolve(noPeer, options));
    }

    [Theory]
    [InlineData("127.0.0.1", null, true)]
    [InlineData("127.0.0.1", "203.0.113.7:8080", true)]
    [InlineData("::1", "203.0.113.7, 10.0.0.1", true)]
    [InlineData("127.0.0.1", "203.0.113.7", false)]
    [InlineData("192.0.2.10", null, false)]
    public void AProxyThatDoesNotNameItsClientProvesNothingAboutTheNetwork(string peer, string? forwarded, bool unknown)
    {
        var context = ContextFor(peer, forwarded);

        Assert.Equal(unknown, ClientIp.IsForwardingUnknown(context, new AppOptions { TrustLoopbackProxy = true }));
        Assert.False(ClientIp.IsForwardingUnknown(context, new AppOptions { TrustLoopbackProxy = false }));
    }

    [Fact]
    public void NonLoopbackIpv6PeerIsReportedAsIs()
    {
        var context = ContextFor("2001:db8::10", "203.0.113.7");

        Assert.Equal("2001:db8::10", ClientIp.Resolve(context, new AppOptions { TrustLoopbackProxy = true }));
    }

    private static DefaultHttpContext ContextFor(string peer, string? forwarded)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwarded is not null) context.Request.Headers["X-Forwarded-For"] = forwarded;
        return context;
    }

    [Fact]
    public void MailDiagnosticsDoNotExposeCredentials()
    {
        Assert.Equal("SMTP 认证失败", MailService.SanitizeError("authentication failed alice@example.invalid password=my-secret"));
        Assert.Equal("SMTP 连接失败", MailService.SanitizeError("TLS connection smtp.private.invalid"));
    }

    [Fact]
    public void EmptySmtpHostKeepsMailDisabled()
    {
        var options = ValidOptions();
        options.Smtp = new SmtpOptions { Host = "", Port = 0 };

        options.Validate();

        Assert.False(options.Smtp.IsConfigured);
    }

    [Theory]
    [InlineData(" ", 465, "sender@example.invalid", "secret", "sender@example.invalid")]
    [InlineData("smtp.example.invalid", 0, "sender@example.invalid", "secret", "sender@example.invalid")]
    [InlineData("smtp.example.invalid", 65536, "sender@example.invalid", "secret", "sender@example.invalid")]
    [InlineData("smtp.example.invalid", 465, " ", "secret", "sender@example.invalid")]
    [InlineData("smtp.example.invalid", 465, "sender@example.invalid", " ", "sender@example.invalid")]
    [InlineData("smtp.example.invalid", 465, "sender@example.invalid", "secret", "not-an-address")]
    public void InvalidEnabledSmtpConfigurationIsRejected(
        string host,
        int port,
        string username,
        string password,
        string from)
    {
        var options = ValidOptions();
        options.Smtp = new SmtpOptions
        {
            Host = host,
            Port = port,
            Username = username,
            Password = password,
            From = from
        };

        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    [Fact]
    public void CompleteSmtpConfigurationIsAccepted()
    {
        var options = ValidOptions();
        options.Smtp = new SmtpOptions
        {
            Host = "smtp.example.invalid",
            Port = 465,
            Username = "sender@example.invalid",
            Password = "secret",
            From = "sender@example.invalid"
        };

        options.Validate();

        Assert.True(options.Smtp.IsConfigured);
    }

    [Theory]
    [InlineData(true, "https://yf.example.invalid", false, false, true)]
    [InlineData(false, "https://yf.example.invalid", true, true, false)]
    [InlineData(false, "http://127.0.0.1:5273", false, false, true)]
    [InlineData(false, "http://localhost:5273", false, false, true)]
    [InlineData(false, "http://yf.lan.invalid", true, false, true)]
    [InlineData(false, "http://yf.lan.invalid", false, true, true)]
    [InlineData(false, "http://yf.lan.invalid", false, false, false)]
    public void InsecureCookiesRequireLoopbackDevelopmentOrExplicitOptIn(
        bool cookieSecure, string webBaseUrl, bool development, bool allowInsecure, bool accepted)
    {
        var options = ValidOptions();
        options.CookieSecure = cookieSecure;
        options.WebBaseUrl = webBaseUrl;
        options.AllowInsecureCookies = allowInsecure;

        if (accepted) options.ValidateCookieSecurity(development);
        else Assert.Throws<InvalidOperationException>(() => options.ValidateCookieSecurity(development));
    }

    [Theory]
    [InlineData("http://10.10.10.10:3340", "http://203.0.113.10:8090", true)]
    [InlineData("https://yf.example.invalid", "https://yf-lan.example.invalid:8443/", true)]
    [InlineData("http://10.10.10.10:3340", "http://10.10.10.10:3340,http://203.0.113.10:8090", false)]
    [InlineData("http://10.10.10.10:3340", "http://203.0.113.10:8090/portal", false)]
    [InlineData("http://10.10.10.10:3340", "https://yf.example.invalid", false)]
    [InlineData("http://10.10.10.10:3340", "", false)]
    public void AdditionalWebOriginsMustBeOriginsWithTheSameScheme(string webBaseUrl, string extra, bool accepted)
    {
        var options = ValidOptions();
        options.WebBaseUrl = webBaseUrl;
        options.AdditionalWebOrigins = [extra];

        if (accepted) options.Validate();
        else Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    [Theory]
    [InlineData("http://localhost:5180", false, true)]
    [InlineData("http://10.10.10.10:3340", false, false)]
    [InlineData("http://10.10.10.10:3340", true, true)]
    public void InsecureCookiesConsiderEveryWebOrigin(string extra, bool allowInsecure, bool accepted)
    {
        var options = ValidOptions();
        options.CookieSecure = false;
        options.WebBaseUrl = "http://127.0.0.1:5273";
        options.AdditionalWebOrigins = [extra];
        options.AllowInsecureCookies = allowInsecure;

        if (accepted) options.ValidateCookieSecurity(isDevelopment: false);
        else Assert.Throws<InvalidOperationException>(() => options.ValidateCookieSecurity(isDevelopment: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public void SessionCapMustBeBounded(int value)
    {
        var options = ValidOptions();
        options.MaxActiveSessionsPerUser = value;

        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    [Theory]
    [InlineData("http://127.0.0.1:5273/portal")]
    [InlineData("http://127.0.0.1:5273/?tenant=demo")]
    [InlineData("http://127.0.0.1:5273/#dashboard")]
    public void WebBaseUrlMustBeAnOrigin(string value)
    {
        var options = ValidOptions();
        options.WebBaseUrl = value;

        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    private static AppOptions ValidOptions() => new()
    {
        ConnectionString = "Server=127.0.0.1;Database=yf_system;User ID=test;Password=test",
        StorageRoot = Path.Combine(Path.GetTempPath(), "yf_options_test", "storage"),
        JwtSecret = "test-jwt-secret-with-at-least-32-bytes"
    };
}
