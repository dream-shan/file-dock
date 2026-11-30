#nullable enable
using System;

namespace FileDockTemperature;

internal static class ServiceVerificationRunner
{
    public static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--self-test")
            return TemperatureRecoveryVerification.Run(args[1]);
        Console.Error.WriteLine("Usage: FileDockTemperature.Verification --self-test <result-directory>");
        return 2;
    }
}
