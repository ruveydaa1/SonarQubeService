using SonarQubeService.Domain.Models;

namespace SonarQubeService.Application.Interfaces;

public interface IScannerService
{
    Task<ScanResult> ScanAsync(
        ScanRequest request,
        Func<ScanProgress, Task>? onProgress = null);
}