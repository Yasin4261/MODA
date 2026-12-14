using System.Net;
using System.Net.Mail;

namespace Moda.Identity;

public interface IAccountEmailDelivery
{
    Task SendConfirmationAsync(string to, string displayName, string link, CancellationToken cancellationToken);
    Task SendPasswordResetAsync(string to, string displayName, string link, CancellationToken cancellationToken);
    Task SendMfaRecoveryChallengeAsync(string to, string displayName, string caseReference, string code, CancellationToken cancellationToken);
    Task SendMfaRecoveryNoticeAsync(string to, string displayName, string caseReference, CancellationToken cancellationToken);
}

public sealed class AccountEmailDelivery(IConfiguration configuration, IWebHostEnvironment environment, ILogger<AccountEmailDelivery> logger)
    : IAccountEmailDelivery
{
    public Task SendConfirmationAsync(string to, string displayName, string link, CancellationToken cancellationToken) =>
        SendAsync(to, displayName, "Verify your MODA email", "Verify your email", link, cancellationToken);

    public Task SendPasswordResetAsync(string to, string displayName, string link, CancellationToken cancellationToken) =>
        SendAsync(to, displayName, "Reset your MODA password", "Reset your password", link, cancellationToken);

    public Task SendMfaRecoveryChallengeAsync(
        string to, string displayName, string caseReference, string code, CancellationToken cancellationToken) =>
        SendMessageAsync(to, displayName, "Confirm MODA account recovery",
            $"Hello {displayName},\n\nMODA support requested an MFA recovery for your account (case {caseReference}).\n\n" +
            $"One-time code: {code}\nThis code expires in 10 minutes. Share it only with the MODA support agent handling this case.\n\n" +
            "If you did not request this, do not share the code and contact MODA support.", cancellationToken,
            suppressDevelopmentBodyLogging: true);

    public Task SendMfaRecoveryNoticeAsync(
        string to, string displayName, string caseReference, CancellationToken cancellationToken) =>
        SendMessageAsync(to, displayName, "MODA account security update",
            $"Hello {displayName},\n\nMODA support completed an MFA reset for your account (case {caseReference}).\n\n" +
            "All previous authenticator and recovery codes were revoked. Your next sign-in requires fresh authenticator enrollment.\n\n" +
            "If you did not request this, contact MODA support immediately and secure your email account.", cancellationToken);

    private async Task SendAsync(string to, string displayName, string subject, string intro, string link, CancellationToken cancellationToken)
    {
        var body = $"Hello {displayName},\n\n{intro}:\n{link}\n\nIf you did not request this, you can ignore this message.";
        await SendMessageAsync(to, displayName, subject, body, cancellationToken,
            suppressDevelopmentBodyLogging: subject == "Reset your MODA password");
    }

    private async Task SendMessageAsync(
        string to,
        string displayName,
        string subject,
        string body,
        CancellationToken cancellationToken,
        bool suppressDevelopmentBodyLogging = false)
    {
        var provider = configuration["Email:Provider"];
        if (string.IsNullOrWhiteSpace(provider))
            provider = environment.IsDevelopment() ? "Console" : "Smtp";

        if (provider.Equals("Console", StringComparison.OrdinalIgnoreCase))
        {
            if (!environment.IsDevelopment())
                throw new InvalidOperationException("Console email delivery is allowed only in Development.");
            if (suppressDevelopmentBodyLogging)
                logger.LogInformation("Local email for {Address}: {Subject}", to, subject);
            else
                logger.LogInformation("Local email for {Address}: {Subject}\n{Body}", to, subject, body);
            return;
        }
        if (!provider.Equals("Smtp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Email:Provider must be Console or Smtp.");

        var host = configuration["Email:Smtp:Host"];
        var fromAddress = configuration["Email:FromAddress"];
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(fromAddress))
            throw new InvalidOperationException("Email:Smtp:Host and Email:FromAddress are required for SMTP delivery.");

        var message = new MailMessage
        {
            From = new MailAddress(fromAddress, configuration["Email:FromName"] ?? "MODA"),
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };
        message.To.Add(new MailAddress(to));
        using var client = new SmtpClient(host, int.TryParse(configuration["Email:Smtp:Port"], out var port) ? port : 25)
        {
            EnableSsl = bool.TryParse(configuration["Email:Smtp:UseSsl"], out var useSsl) && useSsl,
            Timeout = (int)(double.TryParse(configuration["Email:Smtp:TimeoutSeconds"], out var timeout) ? timeout : 15) * 1000
        };
        var username = configuration["Email:Smtp:Username"];
        var password = configuration["Email:Smtp:Password"];
        if (!string.IsNullOrWhiteSpace(username))
            client.Credentials = new NetworkCredential(username, password ?? "");
        await client.SendMailAsync(message, cancellationToken);
    }
}
