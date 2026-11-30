using System.Security.Cryptography;
using System.Text;

namespace Repro.Common.Probe;

/// <summary>SCRAM-SHA-256 client math (RFC 5802 / RFC 7677). Passwords are assumed SASLprep-neutral (ASCII).</summary>
public static class Scram
{
    public static string NewNonce()
    {
        Span<byte> b = stackalloc byte[24];
        RandomNumberGenerator.Fill(b);
        return Convert.ToBase64String(b);
    }

    public static string EscapeUser(string user) => user.Replace("=", "=3D").Replace(",", "=2C");

    public static string ClientFirstBare(string user, string nonce) => $"n={EscapeUser(user)},r={nonce}";

    /// <summary>Returns the client-final message and the expected server signature (base64).</summary>
    public static (string ClientFinal, string ExpectedServerSignature) ClientFinal(string clientFirstBare, string serverFirst, string password, string clientNonce)
    {
        var attrs = Parse(serverFirst);
        var serverNonce = attrs["r"];
        if (!serverNonce.StartsWith(clientNonce, StringComparison.Ordinal)) throw new InvalidOperationException("SCRAM: server nonce does not extend client nonce.");
        var salt = Convert.FromBase64String(attrs["s"]);
        var iterations = int.Parse(attrs["i"]);

        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        var clientKey = HMACSHA256.HashData(salted, "Client Key"u8);
        var storedKey = SHA256.HashData(clientKey);
        var withoutProof = $"c=biws,r={serverNonce}";
        var authMessage = Encoding.UTF8.GetBytes($"{clientFirstBare},{serverFirst},{withoutProof}");
        var clientSignature = HMACSHA256.HashData(storedKey, authMessage);
        var proof = new byte[clientKey.Length];
        for (var i = 0; i < proof.Length; i++) proof[i] = (byte)(clientKey[i] ^ clientSignature[i]);
        var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
        var serverSignature = HMACSHA256.HashData(serverKey, authMessage);
        return ($"{withoutProof},p={Convert.ToBase64String(proof)}", Convert.ToBase64String(serverSignature));
    }

    public static Dictionary<string, string> Parse(string msg) =>
        msg.Split(',').Where(p => p.Length > 2 && p[1] == '=').ToDictionary(p => p[..1], p => p[2..]);
}
