
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using SonarQubeService.Application.Interfaces;
using SonarQubeService.Domain.Models;

namespace SonarQubeService.Infrastructure.SonarQube;

public class SonarQubeScanService : ISonarQubeService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SonarQubeScanService> _logger;

    public SonarQubeScanService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<SonarQubeScanService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task<ScanResult> ScanAsync(ScanRequest request)
    {
        var result = new ScanResult
        {
            AssetId = request.AssetId,
            ScanRunId = request.ScanRunId,
            Scanner = "SonarQube",
            Source = request.Source
        };

        string? tempDirectory = null;

        try
        {
            var baseUrl = _configuration["SonarQube:BaseUrl"]?.TrimEnd('/');
            var token = _configuration["SonarQube:Token"];

            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException(
                    "SonarQube BaseUrl is not configured.");

            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException(
                    "SonarQube Token is not configured.");

            if (!Uri.TryCreate(request.Source, UriKind.Absolute, out var sourceUri) ||
                (sourceUri.Scheme != Uri.UriSchemeHttp &&
                 sourceUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("Invalid repository URL.");
            }

            var projectKey = $"spm-asset-{request.AssetId}";
            var projectName = $"SPM Asset {request.AssetId}";

            using var httpClient = _httpClientFactory.CreateClient();

            httpClient.BaseAddress = new Uri(baseUrl + "/");
            httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);

            await EnsureProjectExistsAsync(
                httpClient,
                projectKey,
                projectName);

            tempDirectory = Path.Combine(
                Path.GetTempPath(),
                "SonarQubeService",
                Guid.NewGuid().ToString());

            Directory.CreateDirectory(tempDirectory);

            await RunProcessAsync(
                "git",
                new[] { "clone", "--depth", "1", request.Source, tempDirectory },
                tempDirectory);

            var commitOutput = await RunProcessAsync(
                "git",
                new[] { "rev-parse", "HEAD" },
                tempDirectory);

            _logger.LogInformation(
                "SonarQube scan commit. AssetId: {AssetId}, Commit: {Commit}",
                request.AssetId,
                commitOutput.Trim());

            var buildTarget = FindBuildTarget(tempDirectory);

            if (buildTarget is null)
            {
                throw new InvalidOperationException(
                    "No .NET solution or project file was found in the repository.");
            }

            await RunProcessAsync(
                "dotnet",
                new[]
                {
                    "sonarscanner",
                    "begin",
                    $"/k:{projectKey}",
                    $"/d:sonar.host.url={baseUrl}",
                    $"/d:sonar.token={token}"
                },
                tempDirectory);

            await RunProcessAsync(
                "dotnet",
                new[]
                {
                    "build",
                    buildTarget,
                    "--no-incremental"
                },
                tempDirectory);

            var endOutput = await RunProcessAsync(
                "dotnet",
                new[]
                {
                    "sonarscanner",
                    "end",
                    $"/d:sonar.token={token}"
                },
                tempDirectory);

            var taskId = FindComputeEngineTaskId(tempDirectory);

            if (string.IsNullOrWhiteSpace(taskId))
            {
                throw new InvalidOperationException(
                    "SonarQube Compute Engine task ID could not be found.");
            }

            await WaitForAnalysisAsync(httpClient, taskId);

            result.Findings = await GetFindingsAsync(
                httpClient,
                projectKey);

            result.Output = endOutput;
            result.Success = true;

            _logger.LogInformation(
                "SonarQube scan completed for Asset {AssetId}. Findings: {Count}",
                request.AssetId,
                result.Findings.Count);
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;

            _logger.LogError(
                ex,
                "SonarQube scan failed for Asset {AssetId}",
                request.AssetId);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempDirectory) &&
                Directory.Exists(tempDirectory))
            {
                try
                {
                    Directory.Delete(tempDirectory, true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Temporary directory could not be deleted.");
                }
            }
        }

        return result;
    }

    private static async Task EnsureProjectExistsAsync(
        HttpClient client,
        string projectKey,
        string projectName)
    {
        var searchResponse = await client.GetAsync(
            $"api/components/show?component={Uri.EscapeDataString(projectKey)}");

        if (searchResponse.IsSuccessStatusCode)
            return;

        if (searchResponse.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            var error = await searchResponse.Content.ReadAsStringAsync();

            throw new HttpRequestException(
                $"SonarQube project check failed. " +
                $"Status: {(int)searchResponse.StatusCode}. Response: {error}");
        }

        var formData = new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["project"] = projectKey,
                ["name"] = projectName
            });

        var createResponse = await client.PostAsync(
            "api/projects/create",
            formData);

        if (!createResponse.IsSuccessStatusCode)
        {
            var error = await createResponse.Content.ReadAsStringAsync();

            throw new HttpRequestException(
                $"SonarQube project creation failed. " +
                $"Status: {(int)createResponse.StatusCode}. Response: {error}");
        }
    }

    private static string? FindBuildTarget(string directory)
    {
        var solutions = Directory.GetFiles(
            directory,
            "*.sln",
            SearchOption.AllDirectories);

        var solutionXFiles = Directory.GetFiles(
            directory,
            "*.slnx",
            SearchOption.AllDirectories);

        var projects = Directory.GetFiles(
            directory,
            "*.csproj",
            SearchOption.AllDirectories);

        if (solutions.Length > 0)
            return solutions[0];

        if (solutionXFiles.Length > 0)
            return solutionXFiles[0];

        if (projects.Length > 0)
            return projects[0];

        return null;
    }

    private static async Task<string> RunProcessAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = new Process
        {
            StartInfo = startInfo
        };

        process.Start();

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();

        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{fileName} command failed. {error}\n{output}");
        }

        return output;
    }

    private static string? FindComputeEngineTaskId(string directory)
    {
        var reportFiles = Directory.GetFiles(
            directory,
            "report-task.txt",
            SearchOption.AllDirectories);

        if (reportFiles.Length == 0)
            return null;

        foreach (var line in File.ReadAllLines(reportFiles[0]))
        {
            if (line.StartsWith("ceTaskId=", StringComparison.Ordinal))
                return line["ceTaskId=".Length..].Trim();
        }

        return null;
    }

    private static async Task WaitForAnalysisAsync(
        HttpClient client,
        string taskId)
    {
        const int maxAttempts = 120;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var response = await client.GetAsync(
                $"api/ce/task?id={Uri.EscapeDataString(taskId)}");

            response.EnsureSuccessStatusCode();

            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());

            var task = json.RootElement.GetProperty("task");
            var status = task.GetProperty("status").GetString();

            if (status == "SUCCESS")
                return;

            if (status == "FAILED" || status == "CANCELED")
            {
                var errorMessage = task.TryGetProperty(
                    "errorMessage",
                    out var error)
                    ? error.GetString()
                    : "Unknown SonarQube analysis error.";

                throw new InvalidOperationException(
                    $"SonarQube analysis {status}: {errorMessage}");
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException(
            "SonarQube analysis did not finish within 10 minutes.");
    }


    private async Task<List<ScanFinding>> GetFindingsAsync(
        HttpClient client,
        string projectKey)
    {
        var findings = new List<ScanFinding>();

        // Aynı kural için tekrar API isteği atmamak amacıyla önbellek.
        var ruleMetadataCache = new Dictionary<string, RuleMetadata>(
            StringComparer.OrdinalIgnoreCase);

        const int pageSize = 500;
        var page = 1;
        int total;

        do
        {
            var url =
                $"api/issues/search?componentKeys={Uri.EscapeDataString(projectKey)}" +
                $"&issueStatuses={Uri.EscapeDataString("OPEN,CONFIRMED")}" +
                $"&p={page}&ps={pageSize}";

            var response = await client.GetAsync(url);
            response.EnsureSuccessStatusCode();

            var responseContent = await response.Content.ReadAsStringAsync();

            using var json = JsonDocument.Parse(responseContent);

            var root = json.RootElement;
            total = root.GetProperty("total").GetInt32();

            _logger.LogInformation(
                "SonarQube active issues retrieved. ProjectKey: {ProjectKey}, Page: {Page}, Total: {Total}",
                projectKey,
                page,
                total);

            foreach (var issue in root.GetProperty("issues").EnumerateArray())
            {
                var checkId = GetString(issue, "rule");
                var issueType = GetString(issue, "type");

                if (!ruleMetadataCache.TryGetValue(
                    checkId,
                    out var ruleMetadata))
                {
                    ruleMetadata = await GetRuleMetadataAsync(
                        client,
                        checkId);

                    ruleMetadataCache[checkId] = ruleMetadata;
                }

                var component = GetString(issue, "component");
                var separatorIndex = component.LastIndexOf(':');

                var filePath = separatorIndex >= 0
                    ? component[(separatorIndex + 1)..]
                    : component;

                // Yeni SonarQube sürümlerinde issueStatus alanı kullanılır.
                // Geriye dönük uyumluluk için status alanını da kontrol ediyoruz.
                var status = GetString(issue, "issueStatus");

                if (string.IsNullOrWhiteSpace(status))
                {
                    status = GetString(issue, "status");
                }

                var finding = new ScanFinding
                {
                    CheckId = checkId,
                    Identifier = GetString(issue, "key"),
                    IdentifierType = "SonarQube",

                    Title = GetString(issue, "message"),
                    VulnerabilityClass = ruleMetadata.Name,
                    Path = filePath,
                    Message = GetString(issue, "message"),

                    IssueType = issueType,
                    Category = GetCategory(issueType),
                    Severity = GetString(issue, "severity"),
                    Status = status,

                    Cwe = ruleMetadata.Cwe,
                    Owasp = ruleMetadata.Owasp,
                    Reference = ruleMetadata.Reference,

                    StartLine = GetInt(issue, "line")
                };

                if (issue.TryGetProperty("textRange", out var textRange))
                {
                    finding.StartLine ??= GetInt(textRange, "startLine");
                    finding.StartColumn = GetInt(textRange, "startOffset");
                    finding.EndLine = GetInt(textRange, "endLine");
                    finding.EndColumn = GetInt(textRange, "endOffset");
                }

                findings.Add(finding);
            }

            page++;

        } while ((page - 1) * pageSize < total);

        return findings;
    }

    private async Task<RuleMetadata> GetRuleMetadataAsync(
        HttpClient client,
        string ruleKey)
    {
        if (string.IsNullOrWhiteSpace(ruleKey))
            return new RuleMetadata();

        try
        {
            var url =
                $"api/rules/search?rule_key={Uri.EscapeDataString(ruleKey)}" +
                "&ps=1&f=name,securityStandards";

            var response = await client.GetAsync(url);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();

                _logger.LogWarning(
                    "SonarQube rule metadata could not be retrieved for {RuleKey}. Status: {StatusCode}. Response: {Response}",
                    ruleKey,
                    (int)response.StatusCode,
                    error);

                return new RuleMetadata();
            }

            using var json = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());

            if (!json.RootElement.TryGetProperty("rules", out var rules) ||
                rules.ValueKind != JsonValueKind.Array ||
                rules.GetArrayLength() == 0)
            {
                _logger.LogWarning(
                    "No SonarQube rule metadata found for {RuleKey}",
                    ruleKey);

                return new RuleMetadata();
            }

            var rule = rules[0];

            var metadata = new RuleMetadata
            {
                Name = GetString(rule, "name")
            };

            if (rule.TryGetProperty(
                "securityStandards",
                out var standards))
            {
                ReadSecurityStandards(standards, metadata);
            }

            _logger.LogInformation(
                "SonarQube metadata retrieved for {RuleKey}. Name: {Name}, CWE: {Cwe}, OWASP: {Owasp}",
                ruleKey,
                metadata.Name,
                metadata.Cwe,
                metadata.Owasp);

            return metadata;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "SonarQube rule metadata lookup failed for {RuleKey}",
                ruleKey);

            return new RuleMetadata();
        }
    }


    private static void ReadSecurityStandards(
        JsonElement standards,
        RuleMetadata metadata)
    {
        if (standards.ValueKind != JsonValueKind.Object)
            return;

        foreach (var standard in standards.EnumerateObject())
        {
            var standardName = standard.Name.ToUpperInvariant();

            var values = new List<string>();
            CollectStandardValues(standard.Value, values);

            if (standardName.Contains("CWE"))
            {
                metadata.Cwe = string.Join(
                    ", ",
                    values.Select(NormalizeCwe).Distinct());
            }
            else if (standardName.Contains("OWASP"))
            {
                metadata.Owasp = string.Join(
                    ", ",
                    values.Distinct());
            }
        }
    }

    private static void CollectStandardValues(
        JsonElement element,
        List<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var stringValue = element.GetString();

                if (!string.IsNullOrWhiteSpace(stringValue))
                    values.Add(stringValue);

                break;

            case JsonValueKind.Number:
                values.Add(element.ToString());
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectStandardValues(item, values);

                break;

            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    CollectStandardValues(property.Value, values);

                break;
        }
    }

    private static string NormalizeCwe(string value)
    {
        var trimmedValue = value.Trim();

        if (trimmedValue.StartsWith(
            "CWE-",
            StringComparison.OrdinalIgnoreCase))
        {
            return trimmedValue.ToUpperInvariant();
        }

        return $"CWE-{trimmedValue}";
    }

    private static string GetCategory(string issueType)
    {
        return issueType.ToUpperInvariant() switch
        {
            "VULNERABILITY" => "SAST",
            "BUG" => "Reliability",
            "CODE_SMELL" => "CodeQuality",
            _ => "Other"
        };
    }

    private static string GetString(
        JsonElement element,
        string property)
    {
        return element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static int? GetInt(
        JsonElement element,
        string property)
    {
        return element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var number)
            ? number
            : null;
    }

    private sealed class RuleMetadata
    {
        public string Name { get; set; } = string.Empty;
        public string Cwe { get; set; } = string.Empty;
        public string Owasp { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
    }
}
