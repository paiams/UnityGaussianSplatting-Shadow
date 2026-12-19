# Optional WebP decoding for SOG

Only SOGs with WebP textures need an extra package. PNG and JPEG use Unity's image decoder. Prefer **lossless** textures: the pixel channels carry numeric data, including quaternion tags and opacity. Lossy compression can change those values. If native plug-ins are unsuitable for your target, convert the SOG offline to SPZ or PLY with PlayCanvas SplatTransform.

## Install in the consuming project

In Unity Package Manager, choose **Install package from git URL** and paste this [upstream Git URL][1]. It pins [com.netpyoung.webp 0.3.22 (MIT)][4].

```text
https://github.com/netpyoung/unity.webp.git?path=unity_project/Assets/unity.webp#0.3.22
```

No change to the Gaussian Splatting package manifest or assembly references is required. A missing or incompatible managed API raises `NotSupportedException` with the image name, package version and conversion alternative. For `InvalidDataException`, check the image and the inner exception: a native loading failure can also surface as a decode error.

## Compatibility and player builds

[GaussianSplatSogReader](../package/Runtime/GaussianSplatSogReader.cs) finds `WebP.Texture2DExt` by reflection in the [unity.webp assembly][6]. Its [0.3.22 public static API][2] is:

```csharp
void GetWebPDimensions(byte[] data, out int width, out int height);
byte[] LoadRGBAFromWebP(byte[] data, ref int width, ref int height, bool mipmaps,
    out WebP.Error error, WebP.Texture2DExt.ScalingFunction scalingFunction = null);
```

The reader checks dimensions first, passes `false` for mipmaps and explicitly supplies `null` for the sixth argument. `MethodInfo.Invoke` cannot omit the optional parameter. The reader checks for [WebP.Error.Success][5] and expects tightly packed RGBA bytes. The decoder writes with a negative stride (bottom row first); the reader restores top-to-bottom splat order. Other package versions are not covered by this pin.

Managed stripping can remove code reached only through reflection. For a player that needs WebP, a conservative [Unity linker configuration][3] in the project's `Assets/link.xml` is:

```xml
<linker>
  <assembly fullname="unity.webp" preserve="all" ignoreIfMissing="1" />
</linker>
```

Merge the assembly entry into an existing `<linker>` if necessary. This preserves the whole managed assembly when present; it does not supply native binaries. Check the plug-in import settings for the target OS and CPU and load a real bundle in the built player, especially with IL2CPP. An Editor pass does not prove player compatibility.

## Verify both paths

Run the [format tests](../package/Editor/GaussianSplatFormatTests.cs) in separate projects using the same Gaussian Splatting sources. Keep graphics enabled for the PNG test and omit `-quit`; the runner exits itself.

```text
Unity.exe -batchmode -projectPath "<project-without-WebP>" -logFile "<no-webp.log>" -executeMethod GaussianSplatting.Editor.GaussianSplatFormatTests.RunBatch
Unity.exe -batchmode -projectPath "<project-with-0.3.22>" -logFile "<webp.log>" -executeMethod GaussianSplatting.Editor.GaussianSplatFormatTests.RunBatch -requireWebP
```

Require exit code 0 and `[FormatTests] PASS` in each log, plus the corresponding marker:

- **Without the package:** `[FormatTests] SOG WebP missing dependency: PASS` verifies the actionable exception on a valid bundle. This is not a decode pass.
- **With the package:** `[FormatTests] SOG v2 lossless WebP bundle: PASS` verifies positions, row order, quaternion tags, opacity and rejection of a truncated `lo.webp`. `-requireWebP` forces this path even if the decoder is missing, so absence fails the run.

The in-memory v2 ZIP uses 1×2 RGBA images encoded with Pillow/libwebp (`lossless=True, exact=True`) and independently decoded with FFmpeg's WebP decoder. The scale and DC codebooks contain only zeros. Truncation retains just the first 12 bytes of the real `lo.webp`.

| Image | Top RGBA | Bottom RGBA |
| --- | --- | --- |
| `lo.webp` | 0, 0, 255, 255 | 255, 255, 0, 255 |
| `hi.webp` and `scales.webp` | 0, 255, 255, 255 | 255, 0, 0, 255 |
| `quats.webp` | 128, 128, 128, 252 | 128, 128, 128, 253 |
| `sh0.webp` | 0, 0, 0, 64 | 0, 0, 0, 192 |

## Sources

[Installation][1] · [Package manifest][4] · [Assembly definition][6] · [Decoder][2] · [Error enum][5] · [Unity 6 linker][3]

[1]: https://raw.githubusercontent.com/netpyoung/unity.webp/0.3.22/README.md
[2]: https://raw.githubusercontent.com/netpyoung/unity.webp/0.3.22/unity_project/Assets/unity.webp/Runtime/Texture2DExt.cs
[3]: https://docs.unity3d.com/6000.0/Documentation/Manual/managed-code-stripping-xml-formatting.html
[4]: https://raw.githubusercontent.com/netpyoung/unity.webp/0.3.22/unity_project/Assets/unity.webp/package.json
[5]: https://raw.githubusercontent.com/netpyoung/unity.webp/0.3.22/unity_project/Assets/unity.webp/Runtime/Error.cs
[6]: https://raw.githubusercontent.com/netpyoung/unity.webp/0.3.22/unity_project/Assets/unity.webp/Runtime/WebP.asmdef
