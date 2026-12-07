using Patchouli.Core.Results;

namespace Patchouli.UI.Device;

/// <summary>A local confirmation row with only the source host and the destination shown to the user.</summary>
public sealed record DeviceManagedFile(
    string RelativePath,
    string? DownloadHost,
    string DestinationPath,
    long? ExpectedBytes,
    bool OverwritesExisting);

public sealed record DeviceManagedFilesPlan(string DisplayName, IReadOnlyList<DeviceManagedFile> Files)
{
    public bool IsEmpty => Files.Count == 0;
    public long TotalExpectedBytes => Files.Sum(file => file.ExpectedBytes ?? 0);
}

public readonly record struct DeviceManagedFileDownloadResult(Result Result, bool IsCancelled);

/// <summary>Runs an authorized transfer in the device's download queue and presents its progress.</summary>
public interface IDeviceManagedFileDownloads
{
    Task<DeviceManagedFileDownloadResult> RunAsync(string title, DeviceManagedFilesPlan plan,
        Func<IProgress<double>?, CancellationToken, Task<Result>> download,
        CancellationToken cancellationToken = default);
}

/// <summary>Requests consent before invoking the supplied verified transfer.</summary>
public interface IDeviceManagedFileInteraction
{
    Task<Result> ConfirmAndDownloadAsync(DeviceManagedFilesPlan plan,
        Func<IProgress<double>?, CancellationToken, Task<Result>> download,
        CancellationToken cancellationToken = default);
}
