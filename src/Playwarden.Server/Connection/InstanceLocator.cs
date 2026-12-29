using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Playwarden.Protocol;

namespace Playwarden.Server.Connection;

/// <summary>Finds the open editors by the files they write, and decides which of them to work with.</summary>
internal sealed class InstanceLocator
{
    private const int ReadAttempts = 5;
    private const int ReadPauseMs = 20;

    private readonly string _directory;
    private readonly string _workingDirectory;
    private readonly Func<int, bool> _isEditorRunning;
    private readonly ILogger _logger;

    // The files are read again and again; a broken one is reported once.
    private readonly ConcurrentDictionary<string, string> _reported = new();

    /// <param name="directory">Where editors keep their instance files.</param>
    /// <param name="workingDirectory">The directory in which the agent works.</param>
    /// <param name="isEditorRunning">Tells whether a process id belongs to a running Unity editor.</param>
    public InstanceLocator(
        string directory, string workingDirectory, Func<int, bool> isEditorRunning, ILogger<InstanceLocator> logger)
    {
        _directory = directory;
        _workingDirectory = ProjectPaths.Normalize(workingDirectory);
        _isEditorRunning = isEditorRunning;
        _logger = logger;
    }

    /// <summary>After a crash the file stays, and its process id may go to another program.</summary>
    public static bool IsUnityProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            // Exactly: Unity Hub and the licensing client are also running.
            return process.ProcessName.Equals("Unity", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>All open editors with the bridge, also those that reload scripts at the moment.</summary>
    public IReadOnlyList<InstanceInfo> FindRunning()
    {
        if (!Directory.Exists(_directory))
        {
            return [];
        }

        return Directory.GetFiles(_directory, "*.json")
            .Select(Read)
            .OfType<InstanceInfo>()
            .Where(i => _isEditorRunning(i.Pid))
            .OrderBy(i => i.ProjectPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <param name="current">The editor that is in use already: another one never replaces it silently.</param>
    /// <returns>Either the editor or the reason why there is none.</returns>
    public InstanceChoice Choose(InstanceInfo? current)
    {
        var running = FindRunning();
        if (current != null)
        {
            var same = running.FirstOrDefault(i => i.InstanceId == current.InstanceId);
            return same != null
                ? new InstanceChoice(same, null)
                : NoEditor($"The Unity project {current.ProjectPath} is not open in an editor with the bridge.", running);
        }

        var around = running
            .Where(i => ProjectPaths.Contains(i.ProjectPath, _workingDirectory))
            .MaxBy(i => i.ProjectPath.Length);
        if (around != null)
        {
            return new InstanceChoice(around, null);
        }

        if (running.Count == 0)
        {
            return NoEditor("No Unity editor with the bridge is open.", running);
        }

        // An agent started in one project must not change another one only because that one is open.
        if (ProjectPaths.FindProject(_workingDirectory) is { } own)
        {
            return NoEditor($"The Unity project {own}, in which this server was started, is not open in an editor with the bridge.", running);
        }

        return running.Count == 1
            ? new InstanceChoice(running[0], null)
            : NoEditor("Several Unity editors are open, and it is not clear which one to use.", running);
    }

    private static InstanceChoice NoEditor(string message, IReadOnlyList<InstanceInfo> running)
    {
        var hint = running.Count == 0
            ? "Open the project in Unity with the package com.nonichcreate.playwarden installed. get_editor_status tells more."
            : "Call select_unity_instance to use one of the open editors: "
              + string.Join("; ", running.Select(i => $"{i.InstanceId} - {i.ProjectPath}")) + ".";
        return new InstanceChoice(
            null, new ErrorInfo { Code = ErrorCodes.EditorNotConnected, Message = message, Hint = hint });
    }

    private InstanceInfo? Read(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // The editor replaces the file while servers read it.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var info = InstanceInfo.FromJson(reader.ReadToEnd());
                _reported.TryRemove(path, out _);
                return info;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < ReadAttempts)
            {
                Thread.Sleep(ReadPauseMs);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                if (!_reported.TryGetValue(path, out var reported) || reported != e.Message)
                {
                    _reported[path] = e.Message;
                    _logger.LogWarning("Instance file {Path} is skipped: {Error}", path, e.Message);
                }

                return null;
            }
        }
    }
}

/// <summary>Exactly one of the two is set.</summary>
internal sealed record InstanceChoice(InstanceInfo? Instance, ErrorInfo? Problem);
