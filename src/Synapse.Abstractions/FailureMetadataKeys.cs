namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Metadata keys the Synapse packages set and read on failures.
/// </summary>
public static class FailureMetadataKeys
{
    /// <summary>
    ///     Set on an <c>UnauthorizedFailure</c> when the caller lacks a role or a scope, with the name of that role or
    ///     scope as value. It says that the denial depends on the caller alone and reveals nothing about the targeted
    ///     resource, so a transport that hides whether a resource exists may still show the failure.
    /// </summary>
    public const string MissingPermission = "unambitiousfx.synapse/missingPermission";
}
