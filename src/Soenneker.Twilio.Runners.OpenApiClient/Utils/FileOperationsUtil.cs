using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.OpenApi;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.OpenApi.Merger.Abstract;
using Soenneker.Twilio.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.Process.Abstract;
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System.Collections.Generic;

namespace Soenneker.Twilio.Runners.OpenApiClient.Utils;

/// <inheritdoc cref="IFileOperationsUtil" />
public sealed partial class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    [GeneratedRegex("""("example"\s*:\s*")AC[0-9a-fA-F]{32}(?=")""")]
    private static partial Regex AccountSidExample();

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IProcessUtil _processUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IOpenApiMerger _openApiMerger;
    private readonly IOpenApiFixer _openApiFixer;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil, IProcessUtil processUtil, 
        IFileUtil fileUtil, IDirectoryUtil directoryUtil, IOpenApiMerger openApiMerger, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _processUtil = processUtil;
        _kiotaUtil = kiotaUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _openApiMerger = openApiMerger;
        _openApiFixer = openApiFixer;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}", cancellationToken: cancellationToken);

        string openApiFilePath = Path.Combine(gitDirectory, "openapi.json");
        string fixedFilePath = Path.Combine(gitDirectory, "fixed.json");

        await _fileUtil.DeleteIfExists(openApiFilePath, cancellationToken: cancellationToken);
        await _fileUtil.DeleteIfExists(fixedFilePath, cancellationToken: cancellationToken);

        string openApiSourceUrl = _configuration["Twilio:OpenApiGitUrl"] ??
                                  _configuration["Twilio:ClientGenerationUrl"] ??
                                  "https://github.com/twilio/twilio-oai/blob/main/spec/json/";

        (string openApiGitUrl, string? repositorySubdirectory) = ResolveGitRepositorySource(openApiSourceUrl);

        string openApiRepositoryDirectory = await _gitUtil.CloneToTempDirectory(openApiGitUrl, cancellationToken: cancellationToken);

        string openApiDirectory = openApiRepositoryDirectory;

        if (!repositorySubdirectory.IsNullOrWhiteSpace())
        {
            openApiDirectory = Path.Combine(openApiRepositoryDirectory, repositorySubdirectory!);

            if (!await _directoryUtil.Exists(openApiDirectory, cancellationToken))
                throw new DirectoryNotFoundException($"OpenAPI repository subdirectory was not found: {openApiDirectory}");
        }

        _logger.LogInformation("Merging Twilio OpenAPI specs from {OpenApiGitUrl} ({RepositorySubdirectory})...", openApiGitUrl,
            repositorySubdirectory ?? "/");

        OpenApiDocument mergedOpenApiDocument = await _openApiMerger.MergeDirectory(openApiDirectory, cancellationToken);
        string mergedOpenApiJson = _openApiMerger.ToJson(mergedOpenApiDocument);
        // Upstream schema examples sometimes contain account-specific Twilio SIDs.
        mergedOpenApiJson = AccountSidExample().Replace(mergedOpenApiJson, "${1}AC00000000000000000000000000000000");

        await _fileUtil.Write(openApiFilePath, mergedOpenApiJson, true, cancellationToken);
        await _openApiFixer.Fix(openApiFilePath, fixedFilePath, cancellationToken);

        await _kiotaUtil.EnsureInstalled(cancellationToken);

        string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

        await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

        await _kiotaUtil.Generate(fixedFilePath, "TwilioOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

        await BuildAndPush(gitDirectory, srcDirectory, cancellationToken).NoSync();
    }

    private static (string gitUrl, string? repositorySubdirectory) ResolveGitRepositorySource(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out Uri? uri) && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> path = uri.AbsolutePath;
            Span<Range> segments = stackalloc Range[5];
            int count = path.Split(segments, '/', StringSplitOptions.RemoveEmptyEntries);
            if (count >= 2)
            {
                string gitUrl = $"https://github.com/{path[segments[0]]}/{path[segments[1]]}";
                if (count == 5 && (path[segments[2]].Equals("tree", StringComparison.OrdinalIgnoreCase) ||
                                   path[segments[2]].Equals("blob", StringComparison.OrdinalIgnoreCase)))
                {
                    ReadOnlySpan<char> directory = path[segments[4]].TrimEnd('/');
                    if (directory.Contains("//", StringComparison.Ordinal))
                        return (gitUrl, string.Join(Path.DirectorySeparatorChar, directory.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries)));

                    return (gitUrl, string.Create(directory.Length, directory, static (dest, value) =>
                        value.Replace(dest, '/', Path.DirectorySeparatorChar)));
                }

                return (gitUrl, null);
            }
        }

        return (source, null);
    }

    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
            throw new DirectoryNotFoundException($"Generated source directory was not found: {directoryPath}");

        List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
        foreach (string file in files)
        {
            if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                _fileDeleted(_logger, file, null);
            }
        }

        List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
        // Process children before parents without allocating LINQ sorting buffers.
        dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
        foreach (string dir in dirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
            {
                await _directoryUtil.Delete(dir, cancellationToken);
                _directoryDeleted(_logger, dir, null);
            }
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, string srcDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(srcDirectory, Constants.Library + ".csproj");

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
            throw new InvalidOperationException($"Release build failed for generated client project: {projFilePath}");

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
