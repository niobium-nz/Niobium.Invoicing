using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Niobium.Invoicing;

/// <summary>Keeps provider paging state private and binds it to the current biller, group and filter.</summary>
internal static class DirectoryCursor
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = NonceSize + TagSize;
    private const int MaxProviderBytes = 1024;
    private static readonly byte[] Purpose = "Niobium.Invoicing.DirectoryCursor/v1"u8.ToArray();

    internal static string Create(Binding context, string providerCursor, DateTimeOffset now, string secret)
    {
        byte[] provider = Encoding.UTF8.GetBytes(providerCursor);
        if (provider.Length is < 1 or > MaxProviderBytes)
            throw new ApplicationException(InternalError.Conflict, "The directory paging state is unavailable.");
        byte[] plaintext = new byte[8 + provider.Length];
        BinaryPrimitives.WriteInt64BigEndian(plaintext, now.AddMinutes(30).ToUnixTimeSeconds());
        provider.CopyTo(plaintext, 8);

        byte[] envelope = new byte[HeaderSize + plaintext.Length];
        Span<byte> nonce = envelope.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using AesGcm protection = new(Key(secret, context.Kind), TagSize);
        protection.Encrypt(nonce, plaintext, envelope.AsSpan(HeaderSize), envelope.AsSpan(NonceSize, TagSize), Context(context));
        return Base64Url(envelope);
    }

    internal static string Read(Binding context, string cursor, DateTimeOffset now, string secret)
    {
        if (cursor.Length is < 50 or > 1420 || cursor.Any(c => !(Char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw Invalid();
        byte[] envelope;
        try
        {
            string base64 = cursor.Replace('-', '+').Replace('_', '/');
            envelope = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException) { throw Invalid(); }
        if (envelope.Length is <= (HeaderSize + 8) or > (HeaderSize + 8 + MaxProviderBytes)
            || Base64Url(envelope) != cursor)
            throw Invalid();

        byte[] plaintext = new byte[envelope.Length - HeaderSize];
        using AesGcm protection = new(Key(secret, context.Kind), TagSize);
        try
        {
            protection.Decrypt(envelope.AsSpan(0, NonceSize), envelope.AsSpan(HeaderSize), envelope.AsSpan(NonceSize, TagSize),
                plaintext, Context(context));
        }
        catch (CryptographicException) { throw Invalid(); }
        if (BinaryPrimitives.ReadInt64BigEndian(plaintext) <= now.ToUnixTimeSeconds())
            throw Invalid();
        return Encoding.UTF8.GetString(plaintext.AsSpan(8));
    }

    private static byte[] Key(string secret, Kind kind)
    {
        if (String.IsNullOrWhiteSpace(secret))
            throw new ApplicationException(InternalError.InternalServerError, "Directory paging configuration is unavailable.");
        byte[] domain = [.. Purpose, (byte)kind];
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), domain);
    }

    private static byte[] Context(Binding context)
    {
        byte[] name = context.SearchName == null ? [] : Encoding.UTF8.GetBytes(context.SearchName);
        byte[] buffer = new byte[54 + name.Length];
        context.Biller.TryWriteBytes(buffer.AsSpan(0, 16));
        context.Tenant.TryWriteBytes(buffer.AsSpan(16, 16));
        (context.Billee ?? Guid.Empty).TryWriteBytes(buffer.AsSpan(32, 16));
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(48, 4), context.Size);
        buffer[52] = context.IncludeDisabled ? (byte)1 : (byte)0;
        buffer[53] = context.SearchName == null ? (byte)0 : (byte)1;
        name.CopyTo(buffer, 54);
        return buffer;
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static ApplicationException Invalid()
        => new(InternalError.BadRequest, "The continuation is invalid or expired. Restart the listing without it.");

    internal enum Kind : byte
    {
        Invoice = 1,
        Billee = 2,
        ApplicationInvoice = 3,
        ApplicationBillee = 4,
    }

    internal readonly record struct Binding(Kind Kind, Guid Biller, Guid Tenant, Guid? Billee, int Size,
        bool IncludeDisabled = false, string? SearchName = null);
}
