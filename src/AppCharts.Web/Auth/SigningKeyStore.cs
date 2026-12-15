using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Web.Auth;

/// <summary>
/// The key that signs access tokens: 64 random bytes made on first run, kept in the keys volume and encrypted with
/// Data Protection. Losing it only logs everyone out.
/// </summary>
public class SigningKeyStore
{
    public SigningKeyStore(IDataProtectionProvider dataProtection, IConfiguration config)
    {
        var protector = dataProtection.CreateProtector("AppCharts.JwtSigningKey.v1");
        var dir = config["DataProtection:KeysPath"] ?? Path.Combine(AppContext.BaseDirectory, "keys");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "jwt-signing.key");

        byte[] key;
        if (File.Exists(path))
        {
            key = protector.Unprotect(File.ReadAllBytes(path));
        }
        else
        {
            key = RandomNumberGenerator.GetBytes(64);
            File.WriteAllBytes(path, protector.Protect(key));
        }

        Key = new SymmetricSecurityKey(key) { KeyId = "appcharts-1" };
    }

    public SymmetricSecurityKey Key { get; }
}
