using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// 一键打包（Windows64），默认输出 F:/WYnightDemo；也支持打包到 F:/Pack。
///
/// 为什么要有这个脚本：
///   1) 打包产物必须带 `Config/*.xlsx` —— `XlsxConfigLoader` 读的是「exe 同级/Config」，
///      Unity 构建**不会**把工程根的 Config 拷进包；漏拷 = 配表 0 个参数、静默回落 Inspector。
///   2) 固定输出路径/场景，避免每次手点 Build Settings 选错。
///
/// 用法：
///   · 编辑器菜单：Tools/打包到 WYnightDemo、Tools/打包到 Pack(F:/Pack)
///   · 批处理（需先关闭已打开该工程的编辑器）：
///     Unity.exe -batchmode -quit -projectPath "F:\Unity\Project\My project" \
///       -executeMethod BuildToWYnightDemo.PerformBuild -logFile -
///     输出目录可用环境变量 WYNIGHT_BUILD_OUT 覆盖（例如 F:/Pack）。
/// </summary>
public static class BuildToWYnightDemo
{
    private const string OutputDir = "F:/WYnightDemo";
    private const string PackOutputDir = "F:/Pack";
    private const string OutputDirEnvVar = "WYNIGHT_BUILD_OUT";

    [MenuItem("Tools/打包到 WYnightDemo")]
    public static void PerformBuild()
    {
        Build(ResolveOutputDir());
    }

    [MenuItem("Tools/打包到 Pack")]
    public static void PerformPackBuild()
    {
        Build(PackOutputDir);
    }

    /// <summary>批处理默认走 F:/WYnightDemo，可用 WYNIGHT_BUILD_OUT 覆盖。</summary>
    private static string ResolveOutputDir()
    {
        string env = System.Environment.GetEnvironmentVariable(OutputDirEnvVar);
        return string.IsNullOrEmpty(env) ? OutputDir : env;
    }

    private static void Build(string outputDir)
    {
        outputDir = outputDir.Replace('\\', '/').TrimEnd('/');
        string exePath = outputDir + "/WYnightDemo.exe";

        string[] scenes = System.Array.ConvertAll(
            System.Array.FindAll(EditorBuildSettings.scenes, s => s.enabled),
            s => s.path);

        if (scenes.Length == 0)
        {
            Debug.LogError("[Build] Build Settings 里没有启用的场景，已中止。");
            if (Application.isBatchMode) EditorApplication.Exit(1);
            return;
        }

        Directory.CreateDirectory(outputDir);

        var options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = exePath,
            target = BuildTarget.StandaloneWindows64,
            targetGroup = BuildTargetGroup.Standalone,
            options = BuildOptions.None,
        };

        Debug.Log("[Build] 输出目录：" + outputDir);

        BuildReport report = BuildPipeline.BuildPlayer(options);
        bool ok = report != null && report.summary.result == BuildResult.Succeeded;

        if (report != null)
        {
            Debug.Log(string.Format(
                "[Build] {0} → {1}（{2:0.0} MB，{3:0.0}s）",
                report.summary.result, exePath,
                report.summary.totalSize / (1024f * 1024f),
                report.summary.totalTime.TotalSeconds));
        }

        if (ok) CopyConfig(outputDir);

        if (Application.isBatchMode) EditorApplication.Exit(ok ? 0 : 1);
    }

    /// <summary>把工程根 Config/*.xlsx 拷到 exe 同级（覆盖）。</summary>
    private static void CopyConfig(string outputDir)
    {
        string srcDir = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Config");
        string dstDir = Path.Combine(outputDir, "Config");

        if (!Directory.Exists(srcDir))
        {
            Debug.LogWarning("[Build] 找不到 Config 目录，跳过拷贝：" + srcDir);
            return;
        }

        Directory.CreateDirectory(dstDir);
        foreach (string src in Directory.GetFiles(srcDir, "*.xlsx"))
        {
            string dst = Path.Combine(dstDir, Path.GetFileName(src));
            File.Copy(src, dst, true);
            Debug.Log("[Build] 已拷配表：" + dst);
        }
    }
}
