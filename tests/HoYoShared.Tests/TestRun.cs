// Sequential suites share one counter. A test is reported only after all its checks have completed.
internal sealed class TestRun(string root)
{
    public string Root { get; } = root;
    public string PathFor(string name) => Path.Combine(Root, name);
    public string CreateDirectory(string name) => Directory.CreateDirectory(PathFor(name)).FullName;

    public int Passed { get; private set; }

    public void Check(string name, bool passed)
    {
        if (!passed) throw new Exception(name);
        Passed++;
        Console.WriteLine("PASS " + name);
    }

    public void Run(string name, Action test)
    {
        test();
        Check(name, true);
    }

    public static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Assert(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new Exception("Assertion failed: " + expression);
    }

    public static bool FailsWith<T>(Action test) where T : Exception => FailsWith(test, error => error is T);
    public static Task<bool> FailsWithAsync<T>(Func<Task> test) where T : Exception => FailsWithAsync(test, error => error is T);

    public static bool FailsWith(Action test, Func<Exception, bool>? expected = null)
    {
        try { test(); return false; }
        catch (Exception error) when (expected?.Invoke(error) ?? Rejected(error)) { return true; }
    }

    public static async Task<bool> FailsWithAsync(Func<Task> test, Func<Exception, bool>? expected = null)
    {
        try { await test(); return false; }
        catch (Exception error) when (expected?.Invoke(error) ?? Rejected(error)) { return true; }
    }

    static bool Rejected(Exception error) => error is IOException or InvalidDataException or OverflowException or ArgumentException;
}
