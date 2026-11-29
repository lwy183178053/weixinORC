using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

[assembly: AssemblyTitle("智美员工工作台")]
[assembly: AssemblyProduct("智美员工工作台")]
[assembly: AssemblyDescription("智美员工工作台快捷启动器")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]

internal static class LauncherProgram
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            string rootDir = AppDomain.CurrentDomain.BaseDirectory;
            string appDir = Path.Combine(rootDir, "app");
            string targetExe = Path.Combine(appDir, "Client.exe");

            if (!File.Exists(targetExe))
            {
                MessageBoxW(
                    IntPtr.Zero,
                    "未找到程序主体文件：\n" + targetExe + "\n\n请确认已将压缩包内的全部文件（含 app 目录）完整解压后再运行。",
                    "智美员工工作台",
                    0x00000010); // MB_ICONERROR
                return 1;
            }

            string argLine = string.Empty;
            if (args != null && args.Length > 0)
            {
                string[] quoted = new string[args.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i] ?? string.Empty;
                    quoted[i] = a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0
                        ? "\"" + a.Replace("\"", "\\\"") + "\""
                        : a;
                }
                argLine = string.Join(" ", quoted);
            }

            var psi = new ProcessStartInfo
            {
                FileName = targetExe,
                WorkingDirectory = appDir,
                Arguments = argLine,
                UseShellExecute = false
            };

            Process.Start(psi);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBoxW(
                IntPtr.Zero,
                "启动智美员工工作台失败：\n" + ex.Message,
                "智美员工工作台",
                0x00000010);
            return 1;
        }
    }
}
