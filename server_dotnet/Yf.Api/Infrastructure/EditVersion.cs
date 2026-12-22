using System.Security.Cryptography;
using System.Text.Json;

namespace Yf.Api.Infrastructure;

/// <summary>
/// The version of what one edit form shows: a digest of its fields, returned as <c>version</c> and sent back as
/// <c>expectedVersion</c>, so a save based on an outdated form is refused (409/40903) instead of undoing another person's
/// edit. Leave out anything the form does not write (status switches, sign-in times): such a change is no conflict.
/// Compare inside the write transaction, with the row or the management gate locked.
/// </summary>
internal static class EditVersion
{
    internal static string Of(params object?[] fields) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)))[..32];

    /// <summary>A client that sends no version is not checked.</summary>
    internal static void Check(string? expected, string actual)
    {
        if (expected is not null && !StringComparer.Ordinal.Equals(expected, actual))
            throw ApiException.VersionConflict("资料已被其他人修改，本次没有保存。请重新打开后核对再修改");
    }
}
