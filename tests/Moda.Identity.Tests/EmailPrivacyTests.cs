using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Moda.Identity;
using Xunit;

namespace Moda.Identity.Tests;

public sealed class EmailPrivacyTests
{
    [Fact]
    public async Task Development_email_logs_omit_recipient_links_and_recovery_codes()
    {
        var logger = new RecordingLogger();
        var delivery = new AccountEmailDelivery(new ConfigurationBuilder().Build(), new DevelopmentEnvironment(), logger);
        const string recipient = "private@example.invalid";
        const string link = "https://example.invalid/reset?token=private-token";
        const string code = "123456";
        const string caseReference = "private-case";

        await delivery.SendConfirmationAsync(recipient, "Private Name", link, CancellationToken.None);
        await delivery.SendPasswordResetAsync(recipient, "Private Name", link, CancellationToken.None);
        await delivery.SendMfaRecoveryChallengeAsync(recipient, "Private Name", caseReference, code, CancellationToken.None);
        await delivery.SendMfaRecoveryNoticeAsync(recipient, "Private Name", caseReference, CancellationToken.None);

        Assert.Equal(4, logger.Messages.Count);
        var output = string.Join("\n", logger.Messages);
        var structuredOutput = string.Join("\n", logger.StructuredValues);
        foreach (var secret in new[] { recipient, link, code, caseReference, "Private Name" })
        {
            Assert.DoesNotContain(secret, output);
            Assert.DoesNotContain(secret, structuredOutput);
        }
        Assert.Contains("identity_email_verification", output);
        Assert.Contains("identity_password_reset", output);
        Assert.Contains("identity_mfa_recovery_challenge", output);
        Assert.Contains("identity_mfa_recovery_notice", output);
    }

    private sealed class RecordingLogger : ILogger<AccountEmailDelivery>
    {
        public List<string> Messages { get; } = [];
        public List<string> StructuredValues { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                StructuredValues.AddRange(values.Select(value => $"{value.Key}={value.Value}"));
            if (exception is not null)
                StructuredValues.Add(exception.ToString());
        }
    }

    private sealed class DevelopmentEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Moda.Identity.Tests";
        public string ContentRootPath { get; set; } = "/";
        public string WebRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
