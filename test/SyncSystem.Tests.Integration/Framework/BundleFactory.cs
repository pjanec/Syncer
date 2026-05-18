namespace SyncSystem.Tests.Integration.Framework;

public static class BundleFactory
{
    /// <summary>Creates a simple source directory with <paramref name="count"/> files.</summary>
    public static string CreateSimpleSource(TestFsLayout fs, string name, int count = 3)
    {
        var dir = Path.Combine(fs.SourceRoot, name);
        Directory.CreateDirectory(dir);

        for (int i = 0; i < count; i++)
        {
            File.WriteAllText(
                Path.Combine(dir, $"file{i:D2}.txt"),
                $"content for {name} file {i} - {Guid.NewGuid()}");
        }
        return dir;
    }

    /// <summary>Creates a source directory with nested subdirectories.</summary>
    public static string CreateNestedSource(TestFsLayout fs, string name)
    {
        var dir = Path.Combine(fs.SourceRoot, name);
        Directory.CreateDirectory(Path.Combine(dir, "sub1"));
        Directory.CreateDirectory(Path.Combine(dir, "sub2"));

        File.WriteAllText(Path.Combine(dir, "root.txt"), $"root content - {Guid.NewGuid()}");
        File.WriteAllText(Path.Combine(dir, "sub1", "a.txt"), $"sub1 content a - {Guid.NewGuid()}");
        File.WriteAllText(Path.Combine(dir, "sub1", "b.txt"), $"sub1 content b - {Guid.NewGuid()}");
        File.WriteAllText(Path.Combine(dir, "sub2", "c.txt"), $"sub2 content c - {Guid.NewGuid()}");
        return dir;
    }

    /// <summary>Creates a source directory with binary-looking content.</summary>
    public static string CreateBinarySource(TestFsLayout fs, string name)
    {
        var dir = Path.Combine(fs.SourceRoot, name);
        Directory.CreateDirectory(dir);

        var rng  = new Random(42);
        var data = new byte[1024];
        rng.NextBytes(data);
        File.WriteAllBytes(Path.Combine(dir, "binary.dat"), data);
        return dir;
    }

    /// <summary>Creates a source directory that is a copy of <paramref name="sourceDir"/>
    /// with one file changed.</summary>
    public static string CreateModifiedCopy(
        TestFsLayout fs, string name, string sourceDir, string changedFileName = "changed.txt")
    {
        var dir = Path.Combine(fs.SourceRoot, name);
        if (Directory.Exists(sourceDir))
        {
            // Copy all files
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel  = Path.GetRelativePath(sourceDir, file);
                var dest = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
        // Add/change the marker file
        File.WriteAllText(Path.Combine(dir, changedFileName), $"modified - {Guid.NewGuid()}");
        return dir;
    }
}
