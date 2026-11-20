
using Microsoft.AspNetCore.Mvc;
using SonarQubeService.Application.Interfaces;
using SonarQubeService.Domain.Models;

namespace SonarQubeService.Controllers;

[ApiController]
[Route("api/sonarqube")]
public class SonarQubeController : ControllerBase
{
    private readonly ISonarQubeService _sonarQubeService;

    public SonarQubeController(ISonarQubeService sonarQubeService)
    {
        _sonarQubeService = sonarQubeService;
    }

    [HttpPost("scan")]
    public async Task<IActionResult> Scan([FromBody] ScanRequest request)
    {
        var result = await _sonarQubeService.ScanAsync(request);
        return Ok(result);
    }
}
