namespace Niobium.Invoicing.Authentication;

internal static class OAuthEndpoint
{
    internal static bool IsHttpsIdentifier(string? value) => value is { Length: > 0 and <= 2048 } && value == value.Trim()
        && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
}
