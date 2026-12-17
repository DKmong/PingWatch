using System.Reflection;

// 실행 파일의 제품 버전(파일 속성)과 업데이트 확인이 같은 값을 쓴다. 릴리스 태그는 이 값 앞에 v를 붙인다.
[assembly: AssemblyTitle("PingWatch")]
[assembly: AssemblyProduct("PingWatch")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion(PingWatch.AppVersion.Text)]

namespace PingWatch
{
    static class AppVersion
    {
        // 릴리스를 낼 때 이 값을 올린다. 올리지 않은 빌드는 업데이트에서 새 버전으로 받아들여지지 않는다.
        public const string Text = "1.0.0-rc.5";
    }
}
