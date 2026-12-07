namespace ASync.Api.Options;

/// <summary>
/// The server's SMTP settings (<c>Smtp__*</c>), used by every person's e-mail channel. Unset <c>Smtp__Host</c> = no e-mail.
/// <c>Smtp__Security</c>: <c>StartTls</c> (default; <c>SslOnConnect</c> when the port is 465) or <c>None</c>.
/// </summary>
public sealed record SmtpOptions(string? Host, int Port, string? Username, string? Password, string? From, string Security)
{
    public bool Configured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);

    public static SmtpOptions FromConfiguration(IConfiguration c)
    {
        var port = c.GetValue("Smtp:Port", 587);
        return new SmtpOptions(c["Smtp:Host"], port, c["Smtp:Username"], c["Smtp:Password"], c["Smtp:From"],
            c["Smtp:Security"] is { Length: > 0 } s ? s : port == 465 ? "SslOnConnect" : "StartTls");
    }
}
