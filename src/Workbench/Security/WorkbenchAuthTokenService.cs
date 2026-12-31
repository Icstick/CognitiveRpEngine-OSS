using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace CognitiveRp.Workbench.Security;

/// <summary>
/// Generates and verifies the per-process CSPRNG 256-bit Bearer token using constant-time comparison.
/// </summary>
public sealed class WorkbenchAuthTokenService
{
    private readonly byte[] _expectedTokenBytes;

    public WorkbenchAuthTokenService(string? initialToken = null)
    {
        if (!string.IsNullOrWhiteSpace(initialToken))
        {
            Token = initialToken.Trim();
        }
        else
        {
            Span<byte> randomBytes = stackalloc byte[32];
            RandomNumberGenerator.Fill(randomBytes);
            Token = Base64Url.EncodeToString(randomBytes);
        }

        _expectedTokenBytes = Encoding.UTF8.GetBytes(Token);
    }

    public string Token { get; }

    public bool VerifyAuthorizationHeader(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> candidate = authorizationHeader.AsSpan(prefix.Length).Trim();
        if (candidate.IsEmpty)
        {
            return false;
        }

        byte[] candidateBytes = Encoding.UTF8.GetBytes(candidate.ToString());
        return candidateBytes.Length == _expectedTokenBytes.Length &&
               CryptographicOperations.FixedTimeEquals(candidateBytes, _expectedTokenBytes);
    }

    public bool VerifyRawToken(string? candidateToken)
    {
        if (string.IsNullOrWhiteSpace(candidateToken))
        {
            return false;
        }

        byte[] candidateBytes = Encoding.UTF8.GetBytes(candidateToken.Trim());
        return candidateBytes.Length == _expectedTokenBytes.Length &&
               CryptographicOperations.FixedTimeEquals(candidateBytes, _expectedTokenBytes);
    }
}
