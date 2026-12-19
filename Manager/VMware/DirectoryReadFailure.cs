namespace Manager;

// Only fixed descriptions and numeric exit codes may reach the UI and operations log.
// SSO responses can include signed assertions, account names and endpoint URLs.
internal sealed class DirectoryReadFailure : SafeError
{
    internal DirectoryReadFailure(string command, Result result)
        : base($"vCenter SSO could not {(command == "sso.user.ls" ? "list local users" : "read user membership")} " +
            $"(govc {command}, exit {result.Code}). {Explain(result.Error)}")
    { }

    private static string Explain(string error)
    {
        bool Has(string text) => error.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("InvalidTimeRange") || Has("clock skew") || Has("MessageExpired") || Has("InvalidTimeStamp"))
            return "SSO rejected the request time. Check clock synchronization on the manager and vCenter.";
        if (Has("InvalidLogin") || Has("FailedAuthentication") || Has("401 Unauthorized") || Has("invalid credentials"))
            return "SSO rejected authentication. Check the temporary administrator login and SSO domain.";
        if (Has("InsufficientAccess") || Has("NoPermission") || Has("permission") || Has("privilege") ||
            Has("Unauthorized") || Has("AccessDenied") || Has("access denied") || Has("not authorized") || Has("403 Forbidden"))
            return "SSO denied directory access. Use a temporary administrator with local SSO user management rights. Inventory access alone is insufficient.";
        if (Has("InvalidSecurityToken") || Has("InvalidToken") || Has("token expired") || Has("assertion expired"))
            return "SSO rejected the security token. Check clock synchronization and vCenter Security Token Service health.";
        if (Has("503 Service Unavailable") || Has("ServiceUnavailable") || Has("429 Too Many Requests"))
            return "The SSO service is unavailable or busy. Check vCenter service health before retrying.";
        if (Has("404 Not Found") || Has("no endpoint") || Has("lookup service"))
            return "Check vCenter Lookup Service and the registered SSO administration endpoint.";
        if (VCenterTls.Explain(error) is { } transport) return transport;
        if (Has("500 Internal Server Error") || Has("ServerFaultCode"))
            return "vCenter returned a server fault. Inspect the SSO administration and Security Token Service logs at the time of this request.";
        return "Check the temporary administrator’s SSO rights and the vCenter SSO administration and Security Token Service logs.";
    }
}
