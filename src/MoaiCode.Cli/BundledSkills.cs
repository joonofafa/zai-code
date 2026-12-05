using System.IO.Compression;
using MoaiCode.Core;

namespace MoaiCode.Cli;

/// <summary>
/// 바이너리에 임베드된 기본 스킬(자체 저작 21종 + Apache-2.0 공개 스킬 2종)을 첫 실행 시
/// ~/.mate/bundled-skills 로 추출한다. 사용자 스킬 디렉터리(~/.claude/skills 등)와 분리되어
/// 있어 버전 갱신 시 안전하게 재추출 가능. SkillLoader 가 이 경로를 최저 우선순위로 로드.
/// </summary>
public static class BundledSkills
{
    private const string Version = "14";             // 번들 내용 갱신 시 올림 → 재추출 (v14: 클라우드 스킬 4종 aws-security-review·aws-diagnostics·ktcloud-security-review·ktcloud-diagnostics, v13: 상시 스킬 secure-coding, v12: 사내 인프라·오프라인 스킬 9종, v11: MATE Builder 리브랜딩, v10: cross-layer-change-review 자체 저작 번들 등재, xunit-test-writer license 표기)
    private const string ResourceName = "bundled-skills.zip";

    public static string Dir => AppPaths.Combine("bundled-skills");

    public static void EnsureExtracted()
    {
        try
        {
            var marker = Path.Combine(Dir, ".version");
            if (File.Exists(marker) && File.ReadAllText(marker).Trim() == Version)
            {
                return;
            }

            if (Directory.Exists(Dir))
            {
                Directory.Delete(Dir, recursive: true);
            }

            Directory.CreateDirectory(Dir);

            using var stream = typeof(BundledSkills).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return;
            }

            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                zip.ExtractToDirectory(Dir, overwriteFiles: true);
            }

            File.WriteAllText(marker, Version);
        }
        catch
        {
            // 번들 추출 실패는 치명적이지 않다 — 스킬 없이도 동작.
        }
    }
}
