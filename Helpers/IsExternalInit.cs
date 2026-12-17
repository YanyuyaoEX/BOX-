// .NET Framework 4.8 没有 IsExternalInit，补一个空类型让 C# 9+ 的 init 访问器能编译（仅编译器需要，无运行时作用）。
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}
