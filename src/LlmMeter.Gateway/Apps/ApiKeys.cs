using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace LlmMeter.Gateway.Apps;

public static class ApiKeys
{
    private const string Prefix = "llmm_";
    private const int VisibleLength = 11;

    public static string Generate() => Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// A plain SHA-256 is enough here, unlike for passwords: the key is 256 random bits, so there is
    /// nothing to guess offline, and a slow hash would be paid on every proxied request.
    /// </summary>
    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    public static string VisiblePrefix(string key) => key[..VisibleLength];
}
