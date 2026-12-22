using System.Reflection;
using System.Runtime.Versioning;

// 合二为一后只保留一份程序集信息（原来两端各有一份 5.7.2.0）。
// VS-01: 显式声明 .NET Framework 4.8 目标框架，避免裸调 csc.exe 直编落入 .NET 4.0 兼容模式
// 而触发 DoNotScaleForDpiChanges=true 导致 PerMonitorV2 跨屏 DPI 缩放与 DpiChanged 失效。
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyTitle("SpanScreen 跨屏")]
[assembly: AssemblyProduct("SpanScreen 跨屏")]
[assembly: AssemblyDescription("局域网远程协助、扩展屏、多屏协同与 AI 应用共享（合二为一：被控端 + 控制端）")]
[assembly: AssemblyVersion("7.0.0.0")]
[assembly: AssemblyFileVersion("7.0.0.0")]
