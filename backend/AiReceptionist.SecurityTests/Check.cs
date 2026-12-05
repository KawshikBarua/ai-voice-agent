namespace AiReceptionist.SecurityTests;

internal static class Check
{
    public static int Failures { get; private set; }

    public static void That(bool condition, string name)
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}");
        if (!condition) Failures++;
    }
}
