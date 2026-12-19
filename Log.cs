using System;

namespace DdsPacker;

internal static class Log
{
    public static void Info(string message) => Console.WriteLine(message);

    public static void Warn(string message) => Console.WriteLine("警告: " + message);

    public static void Error(string message) => Console.WriteLine("错误: " + message);
}
