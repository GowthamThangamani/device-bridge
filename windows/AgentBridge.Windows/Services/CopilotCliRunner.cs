using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Windows.Services;

public sealed class CopilotCliRunner
{
    public const string ModelId = "gpt-6-luna";
    public const string ReasoningEffort = "max";

    public async Task<int> RunPromptAsync(
        string workspace,
        string prompt,
        Action<string> onOutput,
        CancellationToken cancellationToken,
        string? relayUrl = null,
        string? hostToken = null)
    {
        if (!Directory.Exists(workspace))
        {
            throw new DirectoryNotFoundException("The approved workspace no longer exists.");
        }
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("Copilot prompt cannot be blank.", nameof(prompt));
        }
        if (prompt.Length > 20_000)
        {
            throw new ArgumentException("Copilot prompt exceeds the 20,000 character limit.", nameof(prompt));
        }

        using var mcpConfig = CreateMcpConfigLease(relayUrl, hostToken);
        var runnerScript = Path.Combine(AppContext.BaseDirectory, "scripts", "run-copilot.ps1");
        if (!File.Exists(runnerScript))
        {
            throw new FileNotFoundException("The Copilot runner script is missing.", runnerScript);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(runnerScript);
        startInfo.ArgumentList.Add("-Prompt");
        startInfo.ArgumentList.Add(prompt);
        startInfo.ArgumentList.Add("-Model");
        startInfo.ArgumentList.Add(ModelId);
        startInfo.ArgumentList.Add("-ReasoningEffort");
        startInfo.ArgumentList.Add(ReasoningEffort);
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

        var stdoutTask = PumpOutputAsync(process.StandardOutput, "OUT", onOutput);
        var stderrTask = PumpOutputAsync(process.StandardError, "ERR", onOutput);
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
            await process.WaitForExitAsync();
            await Task.WhenAll(stdoutTask, stderrTask);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask);
        return process.ExitCode;
    }

    public static McpConfigLease? CreateMcpConfigLease(
        string? relayUrl,
        string? hostToken)
    {
        if (string.IsNullOrWhiteSpace(relayUrl) && string.IsNullOrWhiteSpace(hostToken))
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(relayUrl) || string.IsNullOrWhiteSpace(hostToken))
        {
            throw new InvalidOperationException(
                "Relay URL and host token must be configured together.");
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
                        ["Authorization"] = $"Bearer {hostToken}"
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
        Action<string> onOutput)
    {
        while (await reader.ReadLineAsync() is { } line)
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
