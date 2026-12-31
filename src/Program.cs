using System;
using System.Reflection;
using System.Windows.Forms;

[assembly:AssemblyTitle("声迹 · VocalTrace")]
[assembly:AssemblyProduct("VocalTrace")]
[assembly:AssemblyDescription("歌曲人声分离、音高识别与同步跟唱谱")]
[assembly:AssemblyVersion("2.0.0.0")]

namespace VocalTrace
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using(var window=new Studio(args.Length==1?args[0]:null)) Application.Run(window);
        }
    }
}
