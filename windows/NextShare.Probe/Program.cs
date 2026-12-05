using NextShare.Probe;

if (args.Length == 0 || args.SequenceEqual(new[] { "--self-test" }))
{
    return SelfTests.Run();
}

if (args.SequenceEqual(new[] { "--live" }))
{
    return ProbeApplication.Run();
}

Console.Error.WriteLine("Usage: NextShare.Probe [--self-test | --live]");
return 2;
