namespace UnityClawer.Core.Projects;

public enum CodeOwner
{
    /// <summary>Code the app authors wrote, or code that cannot be attributed to a known vendor.</summary>
    Game,

    /// <summary>Third-party SDK, asset-store package or middleware shipped inside the app.</summary>
    Library,

    /// <summary>Engine, runtime and BCL code that ships with every Unity build.</summary>
    Framework,
}

/// <summary>
/// Separates the app's own code from everything shipped alongside it.
/// </summary>
/// <remarks>
/// There is no marker in a build that says who wrote a type, so attribution is by
/// vendor prefix. The list is deliberately one-sided: an unknown prefix is treated
/// as game code. Mistaking a library for game code only adds noise to the folder a
/// reader starts in, whereas mistaking game code for a library hides the very thing
/// the tool exists to recover.
/// </remarks>
public static class CodeOwnership
{
    /// <summary>Assemblies every Unity player carries, regardless of what the app does.</summary>
    private static readonly string[] FrameworkAssemblyPrefixes =
    [
        "mscorlib", "netstandard", "System", "Microsoft", "Mono.", "I18N",
        "UnityEngine", "UnityEditor", "Unity.", "Cinemachine",
        // Emitted by the IL2CPP toolchain rather than written by anyone.
        "__Generated", "Cpp2IL",
    ];

    /// <summary>
    /// Assemblies belonging to third-party packages. Matched as a prefix on the assembly
    /// name so a package's satellite assemblies are covered by its base entry, which is
    /// how Unity names them: <c>UniTask</c>, <c>UniTask.Linq</c>, <c>UniTask.DOTween</c>.
    /// </summary>
    private static readonly string[] LibraryAssemblyPrefixes =
    [
        // Async, tweening, animation, UI
        "DOTween", "PrimeTween", "UniTask", "UniRx", "ZLinq", "Coffee.", "Nobi.",
        "spine-", "Dreamteck.", "Sirenix.", "MoreMountains.", "Michsky.", "Lofelt.",
        "AmplifyShaderEditor", "unity-webview", "Rewired", "TigerForge",
        // Ads, analytics, attribution, store, backend SDKs
        "MaxSdk", "AppLovin", "IronSource", "GoogleMobileAds", "AppsFlyer", "Adjust",
        "Facebook.", "Firebase", "GooglePlayGames", "Google.", "Purchasing.",
        "AudienceNetwork", "Vungle", "Tapjoy", "Chartboost", "Mintegral", "Pangle",
        "Amazon", "Photon", "ExitGames",
        // Networking, serialisation, crypto
        "BestHTTP", "Newtonsoft", "LitJson", "BouncyCastle", "ZXing", "K4os", "ICSharpCode",
    ];

    /// <summary>Namespaces owned by the engine, the BCL or the IL2CPP toolchain itself.</summary>
    private static readonly string[] FrameworkNamespacePrefixes =
    [
        "System", "Microsoft", "Mono", "Internal", "Interop", "I18N",
        "UnityEngine", "UnityEditor", "Unity", "TMPro", "Cinemachine",
        "Cpp2ILInjected", "Il2Cpp", "JetBrains", "NUnit", "Cysharp",
    ];

    /// <summary>
    /// Vendors commonly bundled into Unity mobile builds. Matching is by first
    /// namespace segment, so an entry never captures an unrelated namespace that
    /// merely starts with the same letters.
    /// </summary>
    private static readonly HashSet<string> LibraryRootNamespaces = new(StringComparer.OrdinalIgnoreCase)
    {
        // Networking, serialisation, crypto
        "BestHTTP", "Newtonsoft", "LitJson", "SimpleJSON", "Org", "ICSharpCode", "K4os", "ZXing",
        // Tweening, UI, animation middleware
        "DG", "PrimeTween", "Spine", "Coffee", "Nobi", "Dreamteck", "AmplifyShaderEditor",
        "MoreMountains", "Michsky", "TMPro", "RedBlueGames", "Sirenix", "Lofelt", "PaintIn3D",
        // Ads, analytics, attribution, store SDKs
        "GoogleMobileAds", "AppsFlyer", "Facebook", "Firebase", "GooglePlayGames", "Google",
        "AudienceNetwork", "UnityEngine", "Adjust", "com", "Applovin", "AppLovinMax", "IronSource",
        "Vungle", "Tapjoy", "Chartboost", "Bytedance", "Pangle", "Mintegral", "Amazon",
        // Misc packaged assets
        "Crystal", "Balaso", "Beardy", "Fabric", "Photon", "ExitGames", "Rewired", "TigerForge",
    };

    public static CodeOwner ClassifyAssembly(string assemblyName)
    {
        if (assemblyName.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase))
        {
            // The default assembly always holds the app's own scripts, even when
            // asset-store packages were compiled into it as well.
            return CodeOwner.Game;
        }

        foreach (string prefix in FrameworkAssemblyPrefixes)
        {
            if (assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return CodeOwner.Framework;
            }
        }

        foreach (string prefix in LibraryAssemblyPrefixes)
        {
            if (assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return CodeOwner.Library;
            }
        }

        return LibraryRootNamespaces.Contains(RootSegment(assemblyName)) ? CodeOwner.Library : CodeOwner.Game;
    }

    /// <summary>
    /// Classifies a type by namespace, which is what separates the app's scripts from
    /// packages compiled into the same assembly.
    /// </summary>
    public static CodeOwner ClassifyNamespace(string? namespaceName)
    {
        if (string.IsNullOrEmpty(namespaceName))
        {
            // Unity scripts are conventionally written without a namespace, so the
            // global namespace is the app's own code far more often than not.
            return CodeOwner.Game;
        }

        string root = RootSegment(namespaceName);
        foreach (string prefix in FrameworkNamespacePrefixes)
        {
            if (root.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return CodeOwner.Framework;
            }
        }

        return LibraryRootNamespaces.Contains(root) ? CodeOwner.Library : CodeOwner.Game;
    }

    private static string RootSegment(string value)
    {
        int dot = value.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? value : value[..dot];
    }
}
