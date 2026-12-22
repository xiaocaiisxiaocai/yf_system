using System.Net.Sockets;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.SystemManagement;

/// <summary>The configured sender address is invalid: a configuration problem, not a problem of one message.</summary>
internal sealed class SmtpSenderAddressException() : FormatException("发件地址无效");

/// <summary>One message: <see cref="Recipient"/> and <see cref="MoreTo"/> are its To, <see cref="Cc"/> its copies.</summary>
internal sealed record SmtpEnvelope(
    string Recipient, string Subject, string Body, IReadOnlyList<string>? MoreTo = null, IReadOnlyList<string>? Cc = null);
/// <summary>An address the server refused while it took the message for the other recipients; 5xx refusals are permanent.</summary>
internal sealed record SmtpRejectedRecipient(string Address, bool Permanent);
internal sealed record SmtpDeliveryResult(string? DisconnectFailureType, IReadOnlyList<SmtpRejectedRecipient>? Rejected = null);

internal interface ISmtpDelivery
{
    Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct);

    /// <summary>A delivery scope for one flush. The default sends each message independently.</summary>
    ISmtpBatch OpenBatch() => new PassThroughSmtpBatch(this);
}

/// <summary>Messages sent through one batch may share a connection; a batch is used by a single flush only.</summary>
internal interface ISmtpBatch
{
    Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct);
    Task<SmtpDeliveryResult> CloseAsync();
}

internal sealed class PassThroughSmtpBatch(ISmtpDelivery delivery) : ISmtpBatch
{
    public Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct) =>
        delivery.SendAsync(options, envelope, ct);
    public Task<SmtpDeliveryResult> CloseAsync() => Task.FromResult(new SmtpDeliveryResult(null));
}

internal sealed class MailKitSmtpDelivery : ISmtpDelivery
{
    public async Task<SmtpDeliveryResult> SendAsync(
        SmtpOptions options,
        SmtpEnvelope envelope,
        CancellationToken ct)
    {
        var batch = new MailKitSmtpBatch();
        try { await batch.SendAsync(options, envelope, ct); }
        catch { await batch.CloseAsync(); throw; }
        return await batch.CloseAsync();
    }

    public ISmtpBatch OpenBatch() => new MailKitSmtpBatch();

    /// <summary>"Auto" uses implicit TLS on 465 and STARTTLS elsewhere.</summary>
    internal static SecureSocketOptions SocketOptionsFor(SmtpOptions options) => options.Security switch
    {
        "SslOnConnect" => SecureSocketOptions.SslOnConnect,
        "StartTls" => SecureSocketOptions.StartTls,
        _ => options.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
    };

    internal static MimeMessage BuildMessage(SmtpOptions options, SmtpEnvelope envelope)
    {
        if (!MailboxAddress.TryParse(options.From, out var from)
            && !MailboxAddress.TryParse(options.Username, out from))
            throw new SmtpSenderAddressException();
        if (!MailboxAddress.TryParse(envelope.Recipient, out var to))
            throw new FormatException("收件地址无效");

        var message = new MimeMessage();
        message.From.Add(from);
        message.To.Add(to);
        foreach (var address in envelope.MoreTo ?? [])
            message.To.Add(MailboxAddress.TryParse(address, out var more) ? more : throw new FormatException("收件地址无效"));
        foreach (var address in envelope.Cc ?? [])
            message.Cc.Add(MailboxAddress.TryParse(address, out var copy) ? copy : throw new FormatException("收件地址无效"));
        message.Subject = envelope.Subject;
        // Plain text stays the source of truth; the HTML alternative is rendered from it for richer clients.
        message.Body = new BodyBuilder { TextBody = envelope.Body, HtmlBody = MailHtml.Render(envelope.Subject, envelope.Body) }.ToMessageBody();
        return message;
    }

    internal static async Task<SmtpDeliveryResult> CompleteAcceptedDeliveryAsync(
        Func<CancellationToken, Task> disconnect)
    {
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await disconnect(cleanup.Token);
            return new(null);
        }
        catch (Exception error)
        {
            return new(error.GetType().Name);
        }
    }
}

/// <summary>
/// Keeps one authenticated connection for the messages of a single flush. Any failure drops the
/// connection so the next message starts fresh; the connection is closed (QUIT) when the batch ends.
/// </summary>
/// <summary>
/// The SMTP step a delivery failed in, attached to the exception so callers can report it. The diagnostic never
/// contains credentials or the server's raw reply text: only exception types, socket error codes and SMTP status codes.
/// </summary>
internal static class SmtpStage
{
    internal const string Connect = "连接与加密";
    internal const string Authenticate = "登录";
    internal const string Send = "发送";
    private const string Key = "yf.smtp.stage";

    internal static bool Tag(Exception error, string stage)
    {
        if (!error.Data.Contains(Key)) error.Data[Key] = stage;
        return false;
    }

    internal static string? Of(Exception error) => error.Data[Key] as string;

    internal static string Describe(Exception error)
    {
        var parts = new List<string> { "stage=" + (Of(error) ?? "unknown") };
        var chain = new List<string>();
        for (var current = error; current is not null; current = current.InnerException)
        {
            var name = current.GetType().FullName ?? current.GetType().Name;
            if (current is System.Net.Sockets.SocketException socket) name += $"({socket.SocketErrorCode})";
            if (current is SmtpCommandException command) name += $"({(int)command.StatusCode}/{command.ErrorCode})";
            chain.Add(name);
            var enhanced = System.Text.RegularExpressions.Regex.Match(current.Message, @"\b[245]\.\d{1,3}\.\d{1,3}\b").Value;
            var basic = System.Text.RegularExpressions.Regex.Match(current.Message, @"\b[245]\d\d\b").Value;
            if (enhanced.Length > 0) parts.Add("enhanced=" + enhanced);
            else if (basic.Length > 0) parts.Add("smtp=" + basic);
        }
        parts.Insert(1, "type=" + string.Join(" <- ", chain));
        return string.Join("; ", parts.Distinct());
    }
}

/// <summary>Keeps sending when some recipients are refused (MailKit still fails when none is accepted).</summary>
internal sealed class RecipientTrackingSmtpClient : SmtpClient
{
    public List<SmtpRejectedRecipient> Rejected { get; } = [];

    protected override void OnRecipientNotAccepted(MimeMessage message, MailboxAddress mailbox, SmtpResponse response) =>
        Rejected.Add(new(mailbox.Address, (int)response.StatusCode >= 500));
}

internal sealed class MailKitSmtpBatch : ISmtpBatch
{
    private RecipientTrackingSmtpClient? client;
    private string? clientKey;

    public async Task<SmtpDeliveryResult> SendAsync(SmtpOptions options, SmtpEnvelope envelope, CancellationToken ct)
    {
        var message = MailKitSmtpDelivery.BuildMessage(options, envelope);
        var key = string.Join('\n', options.Host, options.Port, options.Security, options.Username, options.Password);
        var stage = SmtpStage.Send;
        try
        {
            if (client is null || clientKey != key || !client.IsConnected)
            {
                await CloseAsync();
                var fresh = new RecipientTrackingSmtpClient { Timeout = 60000 };
                try
                {
                    stage = SmtpStage.Connect;
                    await fresh.ConnectAsync(options.Host, options.Port, MailKitSmtpDelivery.SocketOptionsFor(options), ct);
                    stage = SmtpStage.Authenticate;
                    await fresh.AuthenticateAsync(options.Username, options.Password, ct);
                }
                catch
                {
                    fresh.Dispose();
                    throw;
                }
                client = fresh;
                clientKey = key;
            }
            stage = SmtpStage.Send;
            client.Rejected.Clear();
            await client.SendAsync(message, ct);
            return new(null, client.Rejected.ToArray());
        }
        // Only records which step failed on the exception; never catches.
        catch (Exception error) when (SmtpStage.Tag(error, stage)) { throw; }
        catch (SmtpCommandException) when (client is { IsConnected: true })
        {
            // A rejected recipient or message leaves the session usable (MailKit resets it).
            throw;
        }
        catch
        {
            Drop();
            throw;
        }
    }

    public async Task<SmtpDeliveryResult> CloseAsync()
    {
        var current = client;
        client = null;
        clientKey = null;
        if (current is null) return new(null);
        try
        {
            return current.IsConnected
                ? await MailKitSmtpDelivery.CompleteAcceptedDeliveryAsync(token => current.DisconnectAsync(true, token))
                : new(null);
        }
        finally { current.Dispose(); }
    }

    private void Drop()
    {
        client?.Dispose();
        client = null;
        clientKey = null;
    }
}
