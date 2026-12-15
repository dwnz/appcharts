using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace AppCharts.Services.Security;

/// <summary>
/// Encrypts store credentials at rest with ASP.NET Core Data Protection. The keys live in their own volume (see the
/// README): a copy of the database alone can't decrypt the credentials, and losing the keys means re-entering them.
/// </summary>
public class CredentialProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector protector = provider.CreateProtector("AppCharts.ConnectionCredentials.v1");

    public string Protect<T>(T credentials) => protector.Protect(JsonSerializer.Serialize(credentials));

    public T Unprotect<T>(string encrypted) =>
        JsonSerializer.Deserialize<T>(protector.Unprotect(encrypted))
        ?? throw new InvalidOperationException("Stored credentials are empty");
}
