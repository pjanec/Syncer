namespace SyncSystem.Manifest;

/// <summary>Activation directive embedded in a bundle manifest.</summary>
/// <param name="Mode">How the agent activates this bundle.</param>
/// <param name="TargetPath">
///   Optional relative path under the agent's app-data root.
///   Forward slashes; no <c>..</c> segments.
///   When null the agent uses <c>{appDataRoot}/{bundleId}/active</c>.
/// </param>
public sealed record ActivationDirective(
    ActivationMode Mode,
    string? TargetPath = null);
