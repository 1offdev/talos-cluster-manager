namespace Manager;

internal sealed partial class Granite
{
    // The stable release publishes nightly-tag.txt pointing at the binaries for the same commit.
    internal const string Release = "v1.2.0";
    internal const string Build = "b13368";
    internal const string ModelName = "IBM Granite 4.0 Nano 350M";
    internal const string Quantization = "Q4_K_M";
    private static readonly Artifact Model = new("granite", ModelName, "Assistant", Quantization,
        "https://huggingface.co/ibm-granite/granite-4.0-350m-GGUF/resolve/e9eb7109c8415b16669bb0a2207c151babc4d18a/granite-4.0-350m-Q4_K_M.gguf",
        "771c588a49607f274a2bba3185733607ebe6f74b996ab90e2d6bee0d98bcec52", 236985760);

    private static Artifact Runtime(string platform, string digest) =>
        new("llama", "llama.cpp", "Assistant", Release,
            $"https://github.com/ggml-org/llama.cpp/releases/download/{Build}/llama-{Build}-bin-{platform}.tar.gz",
            digest, 25_000_000);

    private static readonly Artifact? Binary = Toolchain.Current.Platform switch
    {
        "linux-arm64" => Runtime("ubuntu-arm64", "d8d87879ea308f4f3e6bfcd2ed2b913e39da20d1da890958607be6aa51494580"),
        "linux-amd64" => Runtime("ubuntu-x64", "20bc773e5520fd593df1cd7f51d9845f4b7e565296fbda940db739727358ba83"),
        "darwin-arm64" => Runtime("macos-arm64", "615d610946ca893197d29d6fe4fced29db4a65aafc06c6883617902cdf8b066c"),
        _ => null
    };
}
