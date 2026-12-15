using System;
using System.Reflection;
using MCPForUnity.Runtime.Helpers;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Helpers
{
    /// <summary>
    /// UnityAssembliesCompat.GetSimpleName must not throw when Assembly.GetName() does.
    /// On Mono, GetName() has been seen to throw "String conversion error: Illegal byte
    /// sequence" for some assemblies loaded from bytes.
    /// </summary>
    public class AssemblySimpleNameTests
    {
        private sealed class GetNameThrowsAssembly : Assembly
        {
            private readonly string _fullName;
            public GetNameThrowsAssembly(string fullName) { _fullName = fullName; }
            public override string FullName => _fullName;
            public override AssemblyName GetName() =>
                throw new ArgumentException("String conversion error: Illegal byte sequence encounted in the input.");
            public override AssemblyName GetName(bool copiedName) => GetName();
        }

        [Test]
        public void GetSimpleName_NormalAssembly_MatchesGetName()
        {
            var asm = typeof(UnityAssembliesCompat).Assembly;
            Assert.AreEqual(asm.GetName().Name, UnityAssembliesCompat.GetSimpleName(asm));
        }

        [Test]
        public void GetSimpleName_GetNameThrows_FallsBackToFullName()
        {
            var asm = new GetNameThrowsAssembly("HarmonySharedState, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null");
            Assert.AreEqual("HarmonySharedState", UnityAssembliesCompat.GetSimpleName(asm));
        }

        [Test]
        public void GetSimpleName_GetNameThrowsAndNoFullName_ReturnsNull()
        {
            Assert.IsNull(UnityAssembliesCompat.GetSimpleName(new GetNameThrowsAssembly(null)));
            Assert.IsNull(UnityAssembliesCompat.GetSimpleName(null));
        }
    }
}
