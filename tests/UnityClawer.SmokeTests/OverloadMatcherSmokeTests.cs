using UnityClawer.Core.Il2Cpp;

namespace UnityClawer.SmokeTests;

/// <summary>Overload selection from Il2CppDumper C signatures, including the cases that once picked wrong.</summary>
internal static class OverloadMatcherSmokeTests
{
    public static void Run()
    {
        (ulong, string)[] remove =
        [
            (0x10, "JSONNode_o* JSONNode__Remove (JSONNode_o* __this, System_String_o* aKey, const MethodInfo* method);"),
            (0x20, "JSONNode_o* JSONNode__Remove (JSONNode_o* __this, int32_t aIndex, const MethodInfo* method);"),
            (0x30, "JSONNode_o* JSONNode__Remove (JSONNode_o* __this, JSONNode_o* aNode, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("string aKey", remove) == 0x10, "string overload");
        Check(SignatureParameterMatcher.Match("int aIndex", remove) == 0x20, "int overload");
        Check(SignatureParameterMatcher.Match("JSONNode aNode", remove) == 0x30,
            "A class seen as X_o* must not be mistaken for an enum lowered to int32_t.");

        (ulong, string)[] equals =
        [
            (0x40, "bool System_Boolean__Equals (bool* __this, Il2CppObject* obj, const MethodInfo* method);"),
            (0x50, "bool System_Boolean__Equals (bool* __this, bool obj, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("object obj", equals) == 0x40, "object must map to Il2CppObject*, not bool.");

        (ulong, string)[] create =
        [
            (0x60, "System_Delegate_o* System_Delegate__CreateDelegate (System_Type_o* type, System_Reflection_MethodInfo_o* method, const MethodInfo* method);"),
            (0x70, "System_Delegate_o* System_Delegate__CreateDelegate (System_Type_o* type, Il2CppObject* firstArgument, System_Reflection_MethodInfo_o* method, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("Type type, MethodInfo method", create) == 0x60,
            "A real MethodInfo parameter must not be dropped like the trailing runtime one.");

        (ulong, string)[] arrays =
        [
            (0x80, "int32_t M__Pick (System_Int32_array* ratio, int32_t n, const MethodInfo* method);"),
            (0x90, "int32_t M__Pick (System_Single_array* ratio, int32_t n, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("float[] ratio, int n", arrays) == 0x90, "Array element types must be compared.");

        (ulong, string)[] enums =
        [
            (0xA0, "void C__Set (C_o* __this, int32_t suit, const MethodInfo* method);"),
            (0xB0, "void C__Set (C_o* __this, int32_t suit, int32_t rank, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("CardSuit suit", enums) == 0xA0, "An enum lowered to int32_t should still match by arity.");

        (ulong, string)[] nullable =
        [
            (0xE0, "void C__Foo (C_o* __this, int32_t x, const MethodInfo* method);"),
            (0xF0, "void C__Foo (C_o* __this, System_Nullable_int__o x, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("int? x", nullable) == 0xF0, "int? must not resolve to the int overload.");
        Check(SignatureParameterMatcher.Match("int x", nullable) == 0xE0, "int must not resolve to the Nullable overload.");

        (ulong, string)[] tie =
        [
            (0xC0, "void C__Op (C_o* __this, int32_t a, const MethodInfo* method);"),
            (0xD0, "void C__Op (C_o* __this, int32_t b, const MethodInfo* method);"),
        ];
        Check(SignatureParameterMatcher.Match("int a", tie) is null, "Indistinguishable candidates must give no answer.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Overload matcher: " + message);
        }
    }
}
