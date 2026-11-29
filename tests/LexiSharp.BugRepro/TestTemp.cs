namespace LexiSharp.BugRepro;

internal sealed class TestTemp : IDisposable
{
    public TestTemp()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lexisharp-bugrepro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
