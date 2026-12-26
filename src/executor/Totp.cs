using System.Buffers.Binary;
using System.Security.Cryptography;
namespace Ithaca.Executor;

/// Six-digit codes (RFC 6238). Each code works once, and 5 wrong codes in a row lock approvals for 15 minutes.
public class Totp(Config cfg, Store store)
{
    readonly byte[] key = Base32(cfg.TotpSecret);

    public void Verify(string? code)
    {
        store.Write(db =>
        {
            var now = DateTimeOffset.UtcNow;
            if (db.TotpLockedUntil > now)
                throw new UserError($"Too many wrong codes. Try again in {Math.Ceiling((db.TotpLockedUntil.Value - now).TotalMinutes)} min.", 429);
        });
        // Saved before throwing, so the failure count survives restarts.
        var error = store.Write<string?>(db =>
        {
            var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            if (code is { Length: 6 })
                for (var s = step - 1; s <= step + 1; s++)
                    if (CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Compute(s)), System.Text.Encoding.UTF8.GetBytes(code)))
                    {
                        if (s <= db.TotpLastStep) return "That code was already used. Wait for the next one.";
                        db.TotpLastStep = s; db.TotpFailures = 0; db.TotpLockedUntil = null;
                        return null;
                    }
            if (++db.TotpFailures >= 5) { db.TotpFailures = 0; db.TotpLockedUntil = DateTimeOffset.UtcNow.AddMinutes(15); return "Wrong code. Approvals are locked for 15 minutes."; }
            return $"Wrong code. Attempts left: {5 - db.TotpFailures}.";
        });
        if (error is not null) throw new UserError(error, 403);
    }

    public string Compute(long step)
    {
        Span<byte> msg = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(msg, step);
        var h = HMACSHA1.HashData(key, msg); var o = h[^1] & 15;
        return ((BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(o)) & 0x7fffffff) % 1_000_000).ToString("D6");
    }

    static byte[] Base32(string s)
    {
        const string abc = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var r = new List<byte>(); int buf = 0, bits = 0;
        foreach (var c in s.ToUpperInvariant().Where(c => c != '=' && c != ' '))
        {
            var v = abc.IndexOf(c); if (v < 0) throw new InvalidOperationException("Invalid TOTP secret.");
            buf = (buf << 5) | v; bits += 5;
            if (bits >= 8) { bits -= 8; r.Add((byte)(buf >> bits)); buf &= (1 << bits) - 1; }
        }
        return r.Count >= 16 ? [.. r] : throw new InvalidOperationException("TOTP secret is too short.");
    }
}
