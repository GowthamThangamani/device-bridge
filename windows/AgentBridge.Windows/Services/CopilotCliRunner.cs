using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Windows.Services;

public sealed record CopilotRunResult(int ExitCode, string StandardOutput);

public sealed class CopilotCliRunner
{
    private static readonly TimeSpan ProcessStopTimeout = TimeSpan.FromSeconds(10);

    public const string ModelId = "gpt-6-luna";
    public const string ReasoningEffort = "max";
    public const int MaxMobileSummaryLength = 1000;
    public const int MaxPromptLength = 20_000;

    public async Task<CopilotRunResult> RunPromptAsync(
        string workspace,
        string prompt,
        Action<string> onOutput,
        CancellationToken cancellationToken,
        string? relayUrl = null,
        string? mcpToken = null,
        string? sessionId = null,
        string? attachmentPath = null,
        bool disableTools = false,
        string? reasoningEffort = null,
        Action<string, string>? onOutputChunk = null)
    {
        if (!Directory.Exists(workspace))
        {
            throw new DirectoryNotFoundException("The approved workspace no longer exists.");
        }
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("Copilot prompt cannot be blank.", nameof(prompt));
        }
        if (prompt.Length > MaxPromptLength)
        {
            throw new ArgumentException(
                $"Copilot prompt exceeds the {MaxPromptLength:N0} character limit.",
                nameof(prompt));
        }
        if (sessionId is not null && !Guid.TryParseExact(sessionId, "D", out _))
        {
            throw new ArgumentException("Copilot session ID must be a UUID.", nameof(sessionId));
        }
        if (attachmentPath is not null && !File.Exists(attachmentPath))
        {
            throw new FileNotFoundException("The Copilot attachment file does not exist.", attachmentPath);
        }

        using var mcpConfig = CreateMcpConfigLease(relayUrl, mcpToken);
        var runnerScript = Path.Combine(AppContext.BaseDirectory, "scripts", "run-copilot.ps1");
        if (!File.Exists(runnerScript))
        {
            throw new FileNotFoundException("The Copilot runner script is missing.", runnerScript);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "pwsh.exe",
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment.Remove("OPENAI_API_KEY");
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(runnerScript);
        startInfo.ArgumentList.Add("-Prompt");
        startInfo.ArgumentList.Add(prompt);
        startInfo.ArgumentList.Add("-Model");
        startInfo.ArgumentList.Add(ModelId);
        startInfo.ArgumentList.Add("-ReasoningEffort");
        startInfo.ArgumentList.Add(reasoningEffort ?? ReasoningEffort);
        if (sessionId is not null)
        {
            startInfo.ArgumentList.Add("-SessionId");
            startInfo.ArgumentList.Add(sessionId);
        }
        if (attachmentPath is not null)
        {
            startInfo.ArgumentList.Add("-AttachmentPath");
            startInfo.ArgumentList.Add(attachmentPath);
        }
        if (disableTools)
        {
            startInfo.ArgumentList.Add("-DisableTools");
        }
        if (mcpConfig is not null)
        {
            startInfo.ArgumentList.Add("-McpConfig");
            startInfo.ArgumentList.Add(mcpConfig.Path);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("PowerShell did not start the Copilot runner.");
        }

        var capturedOutput = new StringBuilder();
        var stdoutTask = PumpOutputAsync(
            process.StandardOutput,
            "OUT",
            onOutput,
            capturedOutput,
            onOutputChunk);
        var stderrTask = PumpOutputAsync(
            process.StandardError,
            "ERR",
            onOutput,
            onOutputChunk: onOutputChunk);
        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (Win32Exception exception)
            {
                onOutput($"ERR: Could not stop Copilot process: {exception.Message}");
            }
        });

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                catch (Win32Exception exception)
                {
                    throw new InvalidOperationException(
                        "Could not terminate the Copilot process tree after the stop request.",
                        exception);
                }
            }

            try
            {
                await process.WaitForExitAsync().WaitAsync(ProcessStopTimeout);
            }
            catch (TimeoutException exception)
            {
                throw new InvalidOperationException(
                    "The Copilot process tree did not stop within the allowed time.",
                    exception);
            }
            await Task.WhenAll(stdoutTask, stderrTask);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask);
        return new CopilotRunResult(process.ExitCode, capturedOutput.ToString());
    }

    public static string FormatMobileSummary(string standardOutput)
    {
        var response = standardOutput.Trim();
        if (response.Length == 0)
        {
            return "Copilot completed without a text response. Check the Windows host log.";
        }

        const string truncationNotice =
            "\n\n[Response truncated to fit the mobile activity limit.]";
        if (response.Length <= MaxMobileSummaryLength)
        {
            return response;
        }

        return response[..(MaxMobileSummaryLength - truncationNotice.Length)].TrimEnd()
            + truncationNotice;
    }

    public static McpConfigLease? CreateMcpConfigLease(
        string? relayUrl,
        string? mcpToken)
    {
        if (string.IsNullOrWhiteSpace(relayUrl) && string.IsNullOrWhiteSpace(mcpToken))
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(relayUrl) || string.IsNullOrWhiteSpace(mcpToken))
        {
            throw new InvalidOperationException(
                "Relay URL and scoped MCP token must be configured together.");
        }

        var normalizedUrl = RelayHostClient.NormalizeRelayUrl(relayUrl);
        var temporaryDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgentBridge",
            "Temporary");
        Directory.CreateDirectory(temporaryDirectory);
        var path = Path.Combine(
            temporaryDirectory,
            $"agentbridge-mcp-{Guid.NewGuid():N}.json");

        var configuration = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["agentbridge"] = new
                {
                    type = "http",
                    url = $"{normalizedUrl}/mcp",
                    headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = $"Bearer {mcpToken}"
                    }
                }
            }
        };
        var configurationBytes = JsonSerializer.SerializeToUtf8Bytes(configuration);
        try
        {
            using (var output = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            {
                output.Write(configurationBytes);
                output.Flush(flushToDisk: true);
            }

            var lease = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.DeleteOnClose);
            return new McpConfigLease(path, lease);
        }
        catch
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(configurationBytes);
        }
    }

    private static async Task PumpOutputAsync(
        StreamReader reader,
        string streamName,
        Action<string> onOutput,
        StringBuilder? capturedOutput = null,
        Action<string, string>? onOutputChunk = null)
    {
        var buffer = new char[1024];
        var line = new StringBuilder();
        while (true)
        {
            var charactersRead = await reader.ReadAsync(buffer.AsMemory());
            if (charactersRead == 0)
            {
                break;
            }

            capturedOutput?.Append(buffer, 0, charactersRead);
            onOutputChunk?.Invoke(
                streamName,
                new string(buffer, 0, charactersRead));

            for (var index = 0; index < charactersRead; index++)
            {
                var character = buffer[index];
                if (character == '\r')
                {
                    continue;
                }
                if (character == '\n')
                {
                    if (onOutputChunk is null)
                    {
                        onOutput($"{streamName}: {line}");
                    }
                    line.Clear();
                    continue;
                }

                line.Append(character);
            }
        }

        if (line.Length > 0 && onOutputChunk is null)
        {
            onOutput($"{streamName}: {line}");
        }
    }

    public sealed class McpConfigLease(string path, FileStream fileStream) : IDisposable
    {
        public string Path { get; } = path;

        public void Dispose()
        {
            fileStream.Dispose();
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }
}
