using Xunit.Sdk;

namespace SyncSystem.Tests.Integration.Framework;

public static class FsAssertions
{
    public static void FileExists(string path, string? because = null)
    {
        if (!File.Exists(path))
            throw new XunitException(
                $"Expected file to exist: {path}" +
                (because is null ? "" : $" ({because})"));
    }

    public static void DirectoryExists(string path, string? because = null)
    {
        if (!Directory.Exists(path))
            throw new XunitException(
                $"Expected directory to exist: {path}" +
                (because is null ? "" : $" ({because})"));
    }

    public static void FileNotExists(string path, string? because = null)
    {
        if (File.Exists(path))
            throw new XunitException(
                $"Expected file not to exist: {path}" +
                (because is null ? "" : $" ({because})"));
    }

    public static void DirectoryNotExists(string path, string? because = null)
    {
        if (Directory.Exists(path))
            throw new XunitException(
                $"Expected directory not to exist: {path}" +
                (because is null ? "" : $" ({because})"));
    }

    public static void FileSizeEquals(string path, long expectedBytes)
    {
        FileExists(path);
        var actual = new FileInfo(path).Length;
        if (actual != expectedBytes)
            throw new XunitException(
                $"Expected file {path} to be {expectedBytes} bytes but was {actual}.");
    }

    public static void FileContains(string path, string substring)
    {
        FileExists(path);
        var content = File.ReadAllText(path);
        if (!content.Contains(substring, StringComparison.Ordinal))
            throw new XunitException(
                $"Expected file {path} to contain '{substring}'.");
    }

    public static void JsonFileParseable(string path)
    {
        FileExists(path, "should be a valid JSON file");
        try
        {
            var text = File.ReadAllText(path);
            System.Text.Json.JsonDocument.Parse(text).Dispose();
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new XunitException($"File {path} is not valid JSON: {ex.Message}");
        }
    }
}
