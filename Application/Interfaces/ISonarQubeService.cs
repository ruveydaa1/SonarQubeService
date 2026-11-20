
using SonarQubeService.Domain.Models;

namespace SonarQubeService.Application.Interfaces;

public interface ISonarQubeService
{
    Task<ScanResult> ScanAsync(ScanRequest request);
}
