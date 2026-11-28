// AnimBridgeReloadProbe —— 开发期强制域重载的探针。
//
// 背景：Unity 2022.3 对「只改方法体」的脚本变更走 **Hot Reload**（不重载域），
// 而 Hot Reload **无法给已有类型加字段/方法**。AnimBridge 的作业类在开发期经常增删字段，
// 于是出现最迷惑的一种失败：**C# 改完、编译无错，但桥返回的仍是旧字段。**
//
// 判据（不要靠猜）：看 %LOCALAPPDATA%\Unity\Editor\Editor.log 里的
//     Scripting: domain reloads=N
// N=0 就是热重载，新代码没生效。配套的确认方式是「响应里找新字段」。
//
// 用法：改一下下面的 Revision 常量，然后重新请求；**新增类型会迫使完整域重载。**
// 若域重载被压在后台不执行（日志里看不到新的 domain reloads=1），
// 需要让 Unity 窗口获得一次焦点。
//
// 正式使用不需要它，删掉即可。

namespace AnimBridgeInternal
{
    /// <summary>改 <see cref="Revision"/> 的值即可强制一次完整域重载。</summary>
    public static class AnimBridgeReloadProbe
    {
        /// <summary>改动这个数字 → 触发域重载。</summary>
        public const int Revision = 88;
    }
}
