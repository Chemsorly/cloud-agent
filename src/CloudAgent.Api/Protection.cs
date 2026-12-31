using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace CloudAgent.Api;

/// <summary>
/// Encrypts the login cookie and stored secrets with keys derived from the master key. The usual key ring of ASP.NET would need a
/// shared place of its own, and a key to protect that place.
/// </summary>
/// <remarks>Result: 12 bytes nonce, 16 bytes tag, the encrypted data. AES-256-GCM.</remarks>
internal sealed class Protection : IDataProtectionProvider, IDataProtector
{
    private const int Nonce = 12;
    private const int Tag = 16;

    private readonly byte[] _key;

    public Protection(ApiSettings settings) : this(Encoding.UTF8.GetBytes(settings.MasterKey))
    {
    }

    private Protection(byte[] key) => _key = key;

    /// <summary>What was protected for one purpose can't be read for another one.</summary>
    public IDataProtector CreateProtector(string purpose) =>
        new Protection(HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, info: Encoding.UTF8.GetBytes($"protect {purpose}")));

    public byte[] Protect(byte[] plaintext)
    {
        var result = new byte[Nonce + Tag + plaintext.Length];
        var all = result.AsSpan();
        RandomNumberGenerator.Fill(all[..Nonce]);
        using var aes = new AesGcm(_key, Tag);
        aes.Encrypt(all[..Nonce], plaintext, all[(Nonce + Tag)..], all[Nonce..(Nonce + Tag)]);
        return result;
    }

    /// <exception cref="CryptographicException">It was changed, or made with another key.</exception>
    public byte[] Unprotect(byte[] protectedData)
    {
        if (protectedData.Length < Nonce + Tag)
            throw new CryptographicException("Too short.");
        var all = protectedData.AsSpan();
        var plaintext = new byte[protectedData.Length - Nonce - Tag];
        using var aes = new AesGcm(_key, Tag);
        aes.Decrypt(all[..Nonce], all[(Nonce + Tag)..], all[Nonce..(Nonce + Tag)], plaintext);
        return plaintext;
    }
}
