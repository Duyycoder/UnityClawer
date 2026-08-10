# PLAN v2 — APK Code Ripper (Unity-focused, maximum recovery)

> ## ⚠️ ĐO THỰC TẾ (2026-08-09) — đã có ground truth, đã sửa bug độ chính xác
> Đã có **project gốc** (`solitaire-sort-stack/`, Unity 6000.0.59f2, backend **IL2CPP**,
> **không dùng obfuscator nào**) và **APK build từ nó** → đo được độ lộ code thật.
>
> **Bug tìm ra:** `ilspycmd -p` decompile cả assembly trong `Parallel.ForEach`;
> **một method lỗi → `DecompilerException` giết toàn bộ assembly**. `Assembly-CSharp`
> chết sau 192 file, mất hàng nghìn class của game.
>
> **Đã sửa:** worker `src/UnityClawer.Decompiler` decompile **từng type, cô lập lỗi**
> (dùng ILSpy như library). Type lỗi vẫn ghi stub chữ ký vào `_failed/`.
> Đã nối vào `Cpp2IlBackend` + `IlSpyBackend` qua `BackendUtilities.DecompileAssemblyAsync`.
>
> | | ILSpy CLI (cũ) | Per-type (mới) |
> |---|---|---|
> | Type ra được từ `Assembly-CSharp.dll` | 192 | **1.922 / 1.930** (8 lỗi) |
> | Class runtime của project bị lộ | 202 (**5,9%**) | 2.127 (**62,6%**) |
>
> **Kết luận an ninh:** tên class/field/method **lộ 100% cleartext** (không obfuscate,
> metadata không mã hóa); method body lộ một phần nhưng đủ hiểu ý đồ.
>
> **GUI:** `src/UnityClawer.Gui` → `http://127.0.0.1:5099` (3 tab: Chạy / Độ lộ code / Xem code).

> Cập nhật: 2026-08-09  
> Trạng thái: **đã có implementation chạy được (CLI + GUI + per-type decompiler)**  
> Nền tảng đã chốt lại: **C#/.NET clean-room, làm mới hoàn toàn**  
> Phạm vi hợp pháp: APK của chính mình hoặc APK được phép phân tích.
> Ưu tiên tuyệt đối đã chốt: **lấy nhiều code nhất có thể; tốc độ, RAM và dung lượng
> output là ưu tiên sau độ phủ recovery**.
> Target game đã chốt: **game được build bằng Unity và C# cho Android**. Unity
> Mono/IL2CPP là critical path; DEX/native Android vẫn được quét để lấy launcher, SDK
> và plugin đi kèm.
> Ràng buộc implementation: **không sửa, không reference và không chép code từ hai
> dự án `AssetRipper/` và `AssetStudio/`**. Hai repo chỉ là tài liệu khảo sát.

## 0. Kết luận điều hành

Không có một decompiler nào phục hồi được toàn bộ source gốc từ mọi APK. Tool đúng cho
mục tiêu “lấy nhiều code nhất có thể” phải là một **orchestrator nhiều backend**, giữ lại
cả kết quả cấp cao lẫn cấp thấp và không tuyên bố sai rằng code sinh ra là source gốc.

APK cần được xem như tối thiểu **4 tầng code**:

| Tầng | Artifact | Output tốt nhất có thể | Backend chính |
|---|---|---|---|
| A. Android managed | `classes*.dex` trong base/feature module | Java-like source, smali, CFG | jadx + apktool; fallback DEX→JAR→Vineflower/CFR |
| B. Unity Mono | `assets/bin/Data/Managed/*.dll` | C# gần source nhất + DLL gốc | ILSpy qua hạ tầng AssetRipper |
| C. Unity IL2CPP | `libil2cpp.so` + `global-metadata.dat` | type/signature, C# thử nghiệm, native pseudo-C | Cpp2IL + Il2CppDumper + ILSpy + Ghidra |
| D. Native khác | `lib/<abi>/*.so` | pseudo-C, symbols, strings/xrefs, JNI map | Ghidra headless |

Với target đã chốt, thứ tự ưu tiên recovery là:

1. `Assembly-CSharp*` và các asmdef C# do game sở hữu.
2. Các managed/plugin assembly C# bên thứ ba.
3. IL2CPP method body tương ứng trong `libil2cpp.so` nếu build dùng IL2CPP.
4. DEX launcher/SDK và native plugin `.so` để không bỏ logic ngoài Unity.

Các kết luận quan trọng sau khi đọc lại code workspace:

1. **AssetRipper là nền tốt cho ingest/detect/Unity metadata/Mono/ILSpy**, nhưng không
   phải là một IL2CPP method-body recovery engine hoàn chỉnh trong bản mã nguồn mở.
2. **Không được thiết kế MVP dựa trên giả định `ScriptContentLevel.Level3` tự phục hồi
   method body.** Trong repo này, Level3 chỉ chọn hai hook tĩnh
   `RecoveryProcessingLayers` và `RecoveryOutputFormat`; không có chỗ nào gán
   implementation cho chúng. Khi null, code quay về default output, tức DLL phục hồi
   cấu trúc nhưng method IL2CPP vẫn không có logic đáng tin cậy.
3. **AssetRipper đã có ingest `.apk`, `.apks`, `.apk+`, `.xapk`, `.obb`.** Không cần viết
   lại unzip APK đơn lẻ, nhưng cách giải nén nhiều split vào cùng thư mục có nguy cơ
   ghi đè artifact trùng tên. Ingest mới phải giữ từng split/module riêng rồi mới dựng
   logical view.
4. **AssetStudio không decompile method.** Nó hữu ích để đọc asset/TypeTree và xuất
   `MonoBehaviour` data; với IL2CPP, README yêu cầu dummy DLL từ Il2CppDumper.
5. Plan cũ bỏ sót code native ngoài IL2CPP. Với mục tiêu tối đa, mọi `.so` riêng của app,
   JNI plugin và Unity Burst output đều phải được inventory; `libunity.so` có thể chỉ
   đánh dấu engine để tránh tốn thời gian mặc định.

Kiến trúc đã triển khai: solution mới `UnityClawer.slnx`, gồm `UnityClawer.Core`,
`UnityClawer.Cli` và smoke tests; không có project reference tới hai repo cũ. Các
decompiler chạy qua process adapter có pin phiên bản/checksum. Profile mặc định là
`max`: bật các nhánh
tốn kém như multi-pass jadx, DEX→JAR fallback và Ghidra headless. `balanced`/`fast` chỉ
là lựa chọn người dùng chủ động bật khi muốn đổi độ phủ lấy tốc độ.

---

## 1. Bằng chứng từ hai dự án trong workspace

### 1.1 AssetRipper — phần tái sử dụng được

Workspace đang ở commit `545f34591`, project version `1.3.14`, target `net10.0`.

Các mảnh ghép có thể dùng trực tiếp:

- `Source/AssetRipper.Import/Structure/ZipExtractor.cs`
  - Nhận `.zip`, `.apk`, `.apks`, `.apk+`, `.obb`, `.xapk` và giải nén bằng
    SharpCompress.
  - `.apks`/`.xapk` hiện giải tất cả child APK vào một output chung; đây là điểm cần
    thay/bao ngoài để không mất file do collision.
- `Source/AssetRipper.Import/Platforms/AndroidGameStructure.cs`
  - Dò `assets/bin/Data`, `Managed`, `lib/<abi>/libil2cpp.so`,
    `global-metadata.dat`, Unity version và backend Mono/IL2CPP.
  - Có đường OBB thông qua một Android structure thứ hai.
- `Source/AssetRipper.Import/Structure/GameStructure.cs`
  - API public `GameStructure.Load(...)` đã nối ingest → platform detection → assembly
    manager → asset collection.
- `Source/AssetRipper.Import/Structure/Assembly/Managers/MonoManager.cs`
  - Load toàn bộ managed DLL bằng AsmResolver, giữ stream gốc cho export.
- `Source/AssetRipper.Import/Structure/Assembly/Managers/IL2CppManager.cs`
  - Dùng `AssetRipper.Cpp2IL.Core 1.0.9`, đăng ký x86/x64/ARMv7/ARM64/WASM,
    khởi tạo từ binary + metadata và dựng lại `AssemblyDefinition`.
- `Source/AssetRipper.Export.UnityProjects/Scripts/ScriptDecompiler.cs`
  - Dùng ILSpy whole-project decompiler để xuất cây C#.
- `IAssemblyManager.GetAssemblies()` và `GetStreamForAssembly()` là API public; CLI mới
  có thể xuất mọi assembly trực tiếp, không cần chờ một `MonoScript` asset kích hoạt
  `ScriptExportCollection`.

Điểm phải sửa so với nhận định cũ:

- `ScriptContentLevel.Level3` có mô tả “safely recovered where possible”, nhưng
  `IL2CppManager` chỉ dùng:

  ```text
  RecoveryProcessingLayers ?? DefaultProcessingLayers
  RecoveryOutputFormat      ?? DefaultOutputFormat
  ```

  Repo không có assignment cho hai hook recovery. GUI Free cũng đánh dấu mô tả Level3
  theo trạng thái Premium. Vì vậy, **bản OSS hiện tại không chứng minh được Level3 có
  thêm method body**.
- AssetRipper đã nhận APK trực tiếp; việc cần làm không phải “thêm unzip APK”, mà là
  **ingest đúng module/split, provenance và collision**.
- `ScriptExporter` hiện phục vụ export Unity project và chỉ decompile khi gặp
  `MonoScript`. Tool code-ripping nên có `ManagedCodeExportService` độc lập để luôn xuất
  assembly đã load, kể cả asset parsing thất bại một phần.

### 1.2 AssetStudio — vai trò hỗ trợ, không phải decompiler

Workspace đang ở commit `d158e86` (`support 2022.1`). Dự án dùng Mono.Cecil cho việc
đọc type/serialization, không có ILSpy/dnlib/Cpp2IL pipeline để phục hồi method body.

Điểm mạnh:

- Đọc bundle/serialized assets và nhiều loại asset Unity.
- Dựng TypeTree từ assembly và xuất `MonoBehaviour` thành JSON/dump.
- Hữu ích để lấy config, string, ScriptableObject/MonoBehaviour values; những dữ liệu
  này giúp hiểu code sau khi decompile.

Giới hạn đã xác nhận:

- README yêu cầu người dùng chạy Il2CppDumper để tạo dummy DLL trước khi đọc
  `MonoBehaviour` của game IL2CPP.
- Không có logic machine-code → IL/C#/Java.

Quyết định: **không nhúng AssetStudio vào MVP code recovery**. Dùng AssetRipper asset
pipeline trước; chỉ port/tham khảo phần AssetStudio nếu benchmark cho thấy một định
dạng asset AssetRipper bỏ sót. AssetStudio là MIT; AssetRipper là GPLv3.

---

## 2. Nghiên cứu toolchain và quyết định chọn backend

### 2.1 Android DEX: jadx là chính, smali là ground truth cấp thấp

**jadx**:

- Đọc trực tiếp APK/DEX/AAB/XAPK và sinh Java source.
- Có các mode `auto`, `restructure`, `simple`, `fallback`; có thể xuất CFG/raw CFG và
  chạy single-class.
- README nói rõ không thể decompile 100% mọi code. Vì vậy tool phải parse lỗi và rerun
  class/method thất bại, không chỉ kiểm tra exit code toàn tiến trình.
- Kotlin metadata plugin giúp đặt lại một số tên/construct, nhưng output DEX chính vẫn
  nên được gọi là **Java-like source**, không hứa phục hồi source Kotlin nguyên bản.

Chiến lược:

1. Pass 1: jadx `auto`, resource decode tắt nếu apktool đã đảm nhiệm.
2. Lấy danh sách class/method có comment lỗi/inconsistent code từ log/API.
3. Pass 2 theo class: `simple` để giữ flow tuyến tính và goto khi restructure sai.
4. Pass 3 theo class: `fallback` + raw CFG; ưu tiên “không bỏ instruction” hơn đẹp.
5. Luôn chạy **apktool/baksmali** để có smali đầy đủ và manifest/resource gần nguyên
   bản. Smali là fallback đọc được ngay cả khi Java source không hợp lệ.
6. Nhánh thử nghiệm: DEX→JAR rồi Vineflower/CFR cho class jadx thất bại. Không dùng
   nhánh này làm mặc định vì bước chuyển DEX→JVM bytecode có thể tự làm mất/biến đổi
   semantics. Lưu mọi variant, không ghi đè kết quả jadx.

**Vineflower** được ưu tiên hơn CFR ở nhánh JVM fallback vì đang phát triển tích cực,
chất lượng output hiện đại và có Kotlin decompiler plugin thử nghiệm. **CFR** vẫn là
adapter thứ ba vì có hành vi khác và license MIT, nhưng release chậm hơn.

### 2.2 Unity Mono: AssetRipper + ILSpy

Đây là nhánh độ tin cậy cao nhất:

1. Giữ nguyên mọi DLL/PDB/MDB trong `raw/`.
2. Load toàn bộ DLL qua `MonoManager`.
3. Xuất DLL nguyên bản và ILSpy whole-project C# cho từng assembly.
4. Phân loại assembly:
   - game-owned (`Assembly-CSharp*`, asmdef riêng),
   - third-party SDK/plugin,
   - Unity/framework reference.
5. Mặc định decompile game-owned + third-party; `--max` decompile cả framework nếu
   người dùng thật sự cần.

Không gọi output là “100% source”: tên local/debug info có thể mất, compiler đã biến
đổi async/iterator/lambda, và obfuscator có thể đổi tên/control flow. Tuy nhiên IL còn
giữ method body nên coverage thường cao hơn nhiều so với IL2CPP.

### 2.3 Unity IL2CPP: ba lane, không có đường tắt

IL2CPP đã AOT C# thành machine code. Cần tách ba loại kết quả:

#### Lane C1 — metadata baseline (bắt buộc)

- Chạy Cpp2IL default/dummy output để lấy type, field, property, method signature.
- Chạy Il2CppDumper như backend độc lập khi tương thích, lấy:
  `DummyDll/`, `dump.cs`, `script.json`, `stringliteral.json`, `il2cpp.h`, script Ghidra.
- Đối chiếu hai backend và union type/method map; giữ provenance để biết backend nào
  tạo ra symbol nào.

Lane này cho coverage metadata tốt nhưng **không phải method code**. Il2CppDumper tự
mô tả output là “complete DLL restore (except code)” và chỉ hỗ trợ công khai đến Unity
2022.2, nên không được coi là backend duy nhất cho Unity mới.

#### Lane C2 — Cpp2IL IL recovery thử nghiệm (bật trong `--max`)

- Không dựa vào hook Level3 rỗng trong AssetRipper OSS.
- Dùng adapter cho standalone Cpp2IL được pin theo commit/build đã benchmark; chạy
  output `dll_il_recovery`.
- ILSpy decompile DLL recovery thành C# variant.
- Nếu build Cpp2IL cung cấp method dumps/pseudocode, giữ chúng bên cạnh C#; tài liệu
  Cpp2IL lưu ý CIL phục hồi còn “messy” và pseudo/analysis có thể dễ đọc hơn output qua
  managed decompiler.
- Cô lập adapter qua process lúc đầu vì Cpp2IL development branch là WIP và API/output
  format biến động. Chỉ nhúng `Cpp2IL.Core` sau khi spike chứng minh phiên bản cụ thể.

#### Lane C3 — native analysis (fallback bắt buộc cho coverage tối đa)

- Import từng `libil2cpp.so` vào Ghidra headless.
- Áp type/symbol map từ Il2CppDumper/Cpp2IL; map managed method signature ↔ RVA/VA.
- Script hậu xử lý gọi Ghidra decompiler cho từng function đã map và xuất pseudo-C.
- Lưu disassembly, p-code/pseudo-C, strings và caller/callee khi decompiler timeout.
- Ưu tiên ARM64; phân tích ABI khác nếu hash/code map khác hoặc ARM64 bị bảo vệ.

Il2CppInspector có output Ghidra/IDA phong phú nhưng dự án chính đã tuyên bố ngừng phát
triển. Chỉ dùng như adapter legacy/đối chiếu, không đặt trên critical path.

Với metadata mã hóa/packer/custom loader:

- Phát hiện magic/version/size bất thường, section entropy và lỗi parser.
- Trả trạng thái `protected_or_unsupported`, không báo “không có code”.
- Cung cấp plugin interface nhận binary/metadata đã giải mã từ quy trình được phép.
- Không hứa một heuristic giải mã phổ dụng; mỗi protector có thể cần adapter riêng.

### 2.4 Native `.so` khác: Ghidra headless

Inventory mọi ELF theo module + ABI, không chỉ `libil2cpp.so`:

- JNI/NDK libraries, anti-tamper của chính app, SDK native, Rust/C++, codec tùy biến.
- Unity Burst/AOT generated libraries nếu xuất hiện.
- `libunity.so` và thư viện hệ thống được fingerprint để phân loại engine/vendor; không
  decompile toàn bộ ở mode mặc định.

Output:

- imports/exports, symbols, sections, strings, xrefs;
- pseudo-C cho exported/JNI/reachable functions;
- mapping `Java_*` và heuristic `RegisterNatives` ↔ native method trong DEX;
- call graph và confidence của mapping.

---

## 3. Kiến trúc đề xuất

### 3.1 Vị trí project và packaging

Tạo project mới khi bước vào giai đoạn code:

```text
UnityClawer.slnx
├── src/UnityClawer.Core/
│   ├── Ingestion/
│   ├── Detection/
│   ├── Backends/
│   ├── Reporting/
│   └── Tooling/
├── src/UnityClawer.Cli/
│   ├── Program.cs
│   └── ghidra_scripts/
└── tests/UnityClawer.SmokeTests/
```

Implementation mới không link hoặc chép AssetRipper/AssetStudio. License của
orchestrator mới được quyết định độc lập; việc phân phối kèm binary decompiler vẫn phải
tuân license/notice của từng tool. Đây là thiết kế clean-room kỹ thuật, không phải kết
luận pháp lý tự động.

CLI trước, GUI Web sau. Lý do kỹ thuật: CLI dễ benchmark, retry, CI, headless Ghidra và
ghi lại command provenance. GUI chỉ nên gọi cùng application service, không có pipeline
riêng.

### 3.2 Các abstraction chính

```csharp
IInputIngestor       // APK/AAB/APKS/XAPK/OBB -> module-preserving inventory
IArtifactDetector    // DEX, Unity backend, ABI, native libs, protection signals
IDecompilerBackend   // run + structured result + diagnostics
IToolRunner          // timeout, memory/output cap, stdout/stderr, version/checksum
IResultNormalizer    // canonical type/method/function IDs
IRecoveryScorer      // coverage/confidence, không giả vờ đo correctness
IReportWriter        // JSON bắt buộc, HTML tùy chọn
```

Mỗi backend phải khai báo:

- `tool_id`, version/commit, checksum, license;
- input artifact IDs và SHA-256;
- command/config chính xác;
- timeout/exit code/log;
- output files + SHA-256;
- diagnostics có cấu trúc theo class/method/function nếu backend cho phép.

### 3.3 Ingest đúng cho APK/split/AAB

Không giải nén chồng mọi APK vào một thư mục.

```text
run/raw/
├── container/
├── modules/
│   ├── base/
│   ├── feature_chat/
│   └── config.arm64_v8a/
└── inventory.json
```

Quy tắc:

1. APK đơn: giữ ZIP entry path, CRC/size/hash và extract an toàn.
2. APKS/XAPK/APKM: giữ mỗi child APK như một module/split; sau đó tạo logical union
   không destructive. Nếu hai file cùng path khác hash, giữ cả hai với provenance.
3. AAB:
   - parse mọi module trực tiếp để không bỏ dynamic feature;
   - dùng bundletool tạo APK set để kiểm chứng layout Android thực tế;
   - không chỉ dùng `--mode=universal`, vì tài liệu Android nói universal APK chỉ chứa
     feature module có `dist:fusing include=true`.
4. OBB/asset pack: liên kết vào module inventory; không trộn mất nguồn gốc.
5. DEX collision: đặt canonical ID theo `module/split + dex index + class descriptor`.
6. Native collision: canonical ID theo `module + ABI + path + SHA-256`.
7. Có chống zip-slip, symlink/reparse escape, zip bomb, số entry quá lớn, output quota
   và file-size quota. Tool ngoài chạy trong workdir riêng với timeout.

### 3.4 Pipeline

```text
INPUT
  -> safe ingest + provenance
  -> inventory/detection
  -> parallel independent backends
       A: apktool/smali + jadx passes + optional JVM fallbacks
       B: AssetRipper Mono manager -> raw DLL + ILSpy C#
       C: Cpp2IL/Il2CppDumper -> metadata map
          -> Cpp2IL IL recovery variant
          -> Ghidra IL2CPP pseudo-C
       D: Ghidra native plugins + JNI correlation
  -> normalize symbols/methods
  -> score/select preferred view (không xóa variants)
  -> JSON/HTML report + deterministic output manifest
```

Backends độc lập được chạy song song khi không phụ thuộc output nhau; riêng Ghidra
IL2CPP đợi metadata map. Một backend hỏng không được làm mất output backend khác.

### 3.5 Cây output

```text
output/
├── manifest.json                  # input/tool/config/hash/provenance
├── report.json                    # machine-readable source of truth
├── report.html                    # summary và drill-down
├── raw/
│   ├── modules/
│   ├── dex/
│   ├── managed_dll/
│   └── native/
├── android/
│   ├── preferred/                 # view được scorer chọn
│   ├── variants/jadx-auto/
│   ├── variants/jadx-simple/
│   ├── variants/jadx-fallback/
│   ├── variants/vineflower/
│   ├── smali/
│   ├── cfg/
│   └── resources/
├── unity_mono/
│   ├── csharp/
│   └── dll/
├── unity_il2cpp/
│   ├── metadata/
│   ├── dummy_dll/
│   ├── recovered_csharp_variants/
│   ├── method_dumps/
│   └── native_pseudocode/
├── native/
│   ├── <module>/<abi>/<library>/
│   └── jni-map.json
├── assets_data/                   # optional MonoBehaviour/ScriptableObject JSON
└── logs/
```

---

## 4. Chọn “bản tốt nhất” mà không che giấu mất mát

Không chọn output chỉ dựa trên file dài hơn. Scorer cần đánh giá theo method/class:

- parse được bằng Java/C# parser hay không;
- có marker decompilation failed/inconsistent/bad IL hay không;
- method body rỗng/stub/throw placeholder hay có control flow;
- số basic block/instruction được ánh xạ so với DEX/native baseline;
- type inference unresolved, illegal goto/label, exception handler bị mất;
- backend/version/provenance;
- với APK tự sở hữu có ground truth: signature recall, token/AST/CFG similarity và test
  behavior trên các method fixture an toàn.

Variant được điểm cao nhất trở thành `preferred`, nhưng report luôn link đến mọi
variant và smali/disassembly. Không merge text từ hai decompiler theo heuristic mù vì
có thể sinh code nhìn đẹp nhưng sai semantics.

Canonical trạng thái method/function:

| Trạng thái | Ý nghĩa |
|---|---|
| `high_level_emitted` | Có Java/C#/pseudo-C parse được; chưa khẳng định đúng semantics |
| `high_level_with_warnings` | Có source nhưng backend báo inconsistent/bad IL |
| `low_level_only` | Chỉ có smali/disassembly/p-code/CFG |
| `metadata_only` | Chỉ có type/signature/address, thường gặp IL2CPP dummy DLL |
| `protected_or_unsupported` | Artifact có code nhưng parser bị bảo vệ/không hỗ trợ |
| `failed` | Backend đáng ra xử lý được nhưng thất bại |

Confidence tách thành hai chiều:

- **coverage**: đã thu được artifact ở mức nào;
- **fidelity confidence**: high/medium/low dựa trên cảnh báo và benchmark.

Không xuất một con số “X% source chính xác” khi không có source gốc. Chỉ xuất:

- `% methods with high-level representation`;
- `% methods with low-level representation`;
- `% metadata-only`;
- `% failed/protected`;
- khi có ground truth của chính app, thêm metric fidelity riêng.

---

## 5. CLI đề xuất

```text
apkripper analyze <input.apk|aab|apks|xapk|obb|folder> -o <output>
                  [--profile max|balanced|fast]
                  [--module <name>] [--abi <abi|all>]
                  [--assets-data]
                  [--tool-manifest tools.lock.json]
                  [--resume]
```

Profiles (ưu tiên recovery đã chốt):

- `max` (**mặc định**): mọi jadx mode, JVM fallback, mọi ABI khác hash, Ghidra
  IL2CPP/native, asset data và toàn bộ variants. Backend A thành công không làm dừng
  backend B nếu B vẫn có khả năng bổ sung method/artifact.
- `fast`: inventory + apktool + jadx auto + Mono ILSpy + IL2CPP metadata baseline.
- `balanced`: rerun jadx failed classes, analyze app-owned native exports,
  Cpp2IL recovery adapter nếu đã được benchmark pass.

Exit code phải phân biệt:

- input invalid;
- partial success (một số backend fail);
- total failure;
- protected/unsupported;
- tool dependency missing.

`partial success` vẫn phải xuất report và mọi artifact thành công.

---

## 6. Roadmap triển khai có gate

### Giai đoạn 0 — Spike chứng minh các giả định (đã bắt đầu)

Mục tiêu: không scaffold lớn trước khi biết backend nào thực sự sinh thêm code.

- [x] Build solution clean-room bằng .NET 10: 0 warning, 0 error.
- [ ] Tạo/nhận một APK Unity Mono và một APK Unity IL2CPP được phép phân tích.
- [x] Loại AssetRipper Level3 khỏi implementation; không phụ thuộc hook OSS/Premium.
- [x] Chạy standalone Cpp2IL pinned build với `dll_il_recovery`; đo số method có CIL,
  số ILSpy decompile được và warnings.
- [x] Chạy Il2CppDumper trên APK mẫu cho cả ARM64 và ARMv7.
- [ ] Chạy jadx `auto/simple/fallback` trên cùng DEX; xác định cách lấy diagnostic theo
  class/method ổn định nhất (CLI log, JSON hoặc API/script).
- [ ] Chạy Ghidra headless trên một `libil2cpp.so` ARM64 nhỏ; chứng minh script có thể
  export pseudo-C theo method map.
- [ ] Chốt `tools.lock.json` đầu tiên với version/commit/checksum/license.

**Gate 0 pass khi:** có bảng benchmark thật cho 2 APK mẫu và biết chính xác Cpp2IL build
nào được dùng. Nếu chưa có APK mẫu, không được ước lượng “80%/90% recovery”.

### Giai đoạn 1 — Ingest + inventory đúng (đã hoàn thành bản đầu)

- [x] Tạo solution/project clean-room và command `analyze`.
- [x] Xây module-preserving ingest cho APK/APKS/XAPK/APKM/AAB/OBB/ZIP/folder.
- [x] Viết safe extractor mới; không reuse code từ hai repo tham chiếu.
- [x] Inventory DEX, Unity files, mọi native library, ABI, module, SHA-256.
- [x] Detect Mono/IL2CPP/unknown và metadata header bất thường.
- [x] Thêm extraction quotas, timeout, workdir, report và resume theo input hash.

**Gate 1:** test fixture có hai split cùng chứa `classes.dex` vẫn giữ đủ hai file; AAB
dynamic feature không bị bỏ.

### Giai đoạn 2 — MVP code recovery: Android + Unity Mono + IL2CPP metadata (2–4 ngày)

- [ ] Adapter apktool: manifest/resources/smali.
- [ ] Adapter jadx auto + structured diagnostics.
- [ ] `ManagedCodeExportService`: iterate mọi `IAssemblyManager.GetAssemblies()`, lưu
  DLL và ILSpy decompile C# độc lập với asset export trigger.
- [ ] IL2CPP baseline adapter Cpp2IL + Il2CppDumper; sinh unified method/type map.
- [ ] JSON report v1 và output manifest.

**Gate 2:** một lệnh tạo được Java-like + smali + C# Mono hoặc IL2CPP metadata, report
partial failure đúng, không cần GUI.

### Giai đoạn 3 — Maximum recovery (3–6 ngày, phụ thuộc spike)

- [ ] Rerun jadx class thất bại bằng simple/fallback; lưu raw CFG.
- [ ] DEX→JAR→Vineflower/CFR adapter thử nghiệm và scorer per class/method.
- [ ] Cpp2IL `dll_il_recovery` variant + ILSpy + method dump retention.
- [ ] Ghidra headless IL2CPP pseudo-C export với symbol/type map.
- [ ] Native `.so` analysis + Java native/JNI correlation.
- [ ] HTML report và preferred-view selection.

**Gate 3:** mọi method canonical có trạng thái; không method bị coi là “recovered” chỉ
vì tồn tại trong dummy DLL.

### Giai đoạn 4 — Asset/data correlation và hardening (2–4 ngày)

- [ ] MonoBehaviour/ScriptableObject JSON qua AssetRipper; dùng AssetStudio chỉ làm
  fallback có benchmark.
- [ ] Link serialized class/type, scene references, string literals với code symbols.
- [ ] Process isolation, memory/time/output budgets, cancellation và resume cache.
- [ ] SBOM/license notices, tool checksums, offline tool bundle tùy chọn.
- [ ] Regression corpus và snapshot report schema.

### Giai đoạn 5 — GUI Web (tùy chọn, sau khi CLI ổn)

- [ ] Tab load APK/container, progress per backend, cancel/resume.
- [ ] Drill-down method: preferred source ↔ variants ↔ smali/native.
- [ ] Không fork logic; GUI gọi cùng application service như CLI.

---

## 7. Kế hoạch benchmark và tiêu chí chấp nhận

### 7.1 Corpus tối thiểu

Nên build từ source do chính mình sở hữu để có ground truth:

| Case | Backend | Packaging | ABI/protection |
|---|---|---|---|
| M1 | Unity Mono | APK | ARM64, unobfuscated |
| I1 | Unity IL2CPP | APK | ARM64, unobfuscated |
| I2 | Unity IL2CPP | AAB/APKS | ARM64 + ARMv7, dynamic feature |
| A1 | Android Java/Kotlin | APK | R8 off |
| A2 | Android Java/Kotlin | APK | R8 full/on |
| N1 | JNI/native fixture | split APK | exported + RegisterNatives |

Fixture source nên chứa generics, async/coroutine, iterator, exception filters,
switch/string, reflection, P/Invoke/JNI, Unity serialization, generic sharing và Burst
nếu dự án dùng. Điều này cho biết tool thất bại ở construct nào, không chỉ ở file nào.

### 7.2 Metrics

- Inventory recall: có lấy đủ module/dex/dll/so so với build manifest không.
- Type/method signature recall.
- High-level emission coverage.
- Parse success và warning rate.
- Stub/metadata-only rate.
- Low-level fallback coverage.
- Mapping recall managed IL2CPP ↔ native RVA.
- JNI mapping recall.
- Thời gian, peak memory, output size.
- Ground-truth-only: AST/token/CFG similarity và fixture behavior tests.

### 7.3 Definition of Done cho bản đầu có giá trị

- Không mất artifact do split collision.
- APK Mono: lưu DLL gốc và C# cho mọi game-owned assembly.
- APK IL2CPP: luôn có metadata/type map hoặc báo rõ protected/unsupported; không gọi
  dummy method là recovered body.
- DEX: luôn có smali; class jadx fail có diagnostic và fallback artifact.
- Native app-owned `.so`: ít nhất inventory + symbols/strings; `--max` có pseudo-C cho
  function được map.
- Mọi output có input hash, tool version, command/config và log.
- Report vẫn sinh khi một backend fail.

---

## 8. Rủi ro, giới hạn và cách giảm thiểu

| Rủi ro | Hệ quả | Giảm thiểu |
|---|---|---|
| AssetRipper Level3 OSS không có implementation | MVP tưởng có body nhưng thực tế chỉ stub | Gate 0, Cpp2IL standalone adapter, trạng thái `metadata_only` |
| Cpp2IL development/WIP | API/output thay đổi, CIL sai | process adapter, pin commit/checksum, giữ method dump/native fallback |
| Unity mới/metadata custom | parser fail | multi-backend, version evidence, plugin input đã giải mã, báo unsupported |
| Split overlay collision | mất DEX/lib/asset | module-preserving ingest, hash/provenance, test collision |
| Universal APK bỏ dynamic feature không fuse | thiếu code | parse mọi AAB module và APKS, không chỉ universal APK |
| jadx source đẹp nhưng sai | false confidence | warnings, simple/fallback/smali, scorer, ground-truth corpus |
| DEX→JAR làm biến đổi semantics | fallback gây sai thêm | experimental-only, lưu variant, không overwrite jadx/smali |
| Kotlin/R8/obfuscation mất tên | code khó đọc | metadata/mapping nếu người dùng có, report name quality riêng |
| Ghidra chậm/tốn RAM | run kéo dài | headless queue, function scope, timeouts, cache/resume, `--max` |
| Archive/tool input độc hại | zip bomb/path escape/resource exhaustion | quotas, isolated workdirs/processes, path containment checks |
| License | binary ngoài có điều kiện khác nhau | clean-room không link repo cũ; vẫn cần SBOM/notices từng tool |

Giới hạn nguyên tắc:

- Decompiled output không thể phục hồi comment, format và phần lớn tên local đã mất.
- R8/obfuscator có thể giữ logic nhưng phá tên và structure.
- IL2CPP/native decompilation không đảm bảo tái tạo C# có thể compile hoặc tương đương
  semantics.
- Packer/encryption/custom VM có thể đòi adapter riêng; một tool tổng quát không thể
  bảo đảm tự động giải mọi protection.

---

## 9. Dependency và license strategy

Ưu tiên gọi CLI qua adapter cho jadx/apktool/bundletool/Cpp2IL/Il2CppDumper/Ghidra ở
giai đoạn đầu. Mỗi tool được pin trong `tools.lock.json`, tải riêng có checksum hoặc cho
người dùng trỏ path; không auto-update âm thầm giữa hai benchmark.

| Tool/project | Vai trò | Trạng thái/license cần tính |
|---|---|---|
| AssetRipper | tài liệu khảo sát duy nhất | GPLv3; không phải dependency, không build/reference |
| AssetStudio | tài liệu khảo sát asset duy nhất | MIT; không phải dependency, không build/reference |
| jadx | DEX→Java-like, CFG, resource decode | Apache-2.0 |
| apktool | resource/manifest + smali | Apache-2.0 |
| bundletool | AAB→APKS/layout validation | Android SDK tool; kiểm license khi bundle |
| Cpp2IL | IL2CPP metadata + experimental IL recovery | MIT; development branch WIP |
| Il2CppDumper | dummy DLL + Ghidra metadata/scripts | MIT; public support tới Unity 2022.2 |
| Il2CppInspector | legacy cross-check/Ghidra scripts | AGPLv3; development suspended |
| ILSpy | .NET IL→C# | MIT |
| Ghidra | native analysis/decompiler | Apache-2.0 |
| Vineflower | JVM fallback, Kotlin experiment | Apache-2.0 |
| CFR | secondary JVM fallback | MIT |

Trước release phải tạo SBOM, giữ notices và kiểm license của binary/tool version thực
tế; bảng này là plan kỹ thuật, không thay thế tư vấn pháp lý.

---

## 10. Trạng thái môi trường và quyết định mặc định

Đã kiểm tra máy hiện tại:

- Có .NET SDK `10.0.301`, phù hợp target `net10.0` của AssetRipper.
- Có JDK 17 từ Unity Editor và bộ decompiler portable trong `tools/`.
- Có APK mẫu `solitaire-sort-stack-Solitaire Stack Sort-1284.apk`; detector xác nhận
  Unity IL2CPP, 17 DEX, ARM64 + ARMv7, 1 metadata và 38 native libraries.
- Solution clean-room build Release thành công; smoke tests APK/split/AAB/path traversal
  và end-to-end report đều pass.
- Hai repo `AssetRipper/` và `AssetStudio/` không có diff.

Các mặc định đề xuất để không cần chờ thêm quyết định kiến trúc:

1. **CLI trước**, GUI Web để sau.
2. **Tầng Android đầy đủ**: jadx multi-pass + smali + JVM fallback trong profile mặc
   định `max`.
3. **Ghidra nằm trong profile mặc định `max`**, và spike Ghidra là bắt buộc để chứng
   minh đường fallback IL2CPP.
4. **Asset/data export là giai đoạn sau**, không làm chậm code MVP.
5. Cần tối thiểu một APK Mono và một APK IL2CPP được phép phân tích trước Gate 0.
6. **Target chính là Unity/C# Android**; các backend Android thuần là nhánh bổ sung,
   không được làm chậm việc hoàn thiện Mono/IL2CPP critical path.

---

## 11. Tài liệu nguồn đã đối chiếu

Nguồn chính thức/primary được dùng để kiểm chứng plan:

- AssetRipper repository và license: <https://github.com/AssetRipper/AssetRipper>
- Cpp2IL development README: <https://github.com/SamboyCoding/Cpp2IL/blob/development/README.md>
- Cpp2IL Core README: <https://github.com/SamboyCoding/Cpp2IL/blob/development/Cpp2IL.Core/README_CORE.md>
- jadx README/CLI modes: <https://github.com/skylot/jadx>
- apktool documentation: <https://apktool.org/>
- Android bundletool: <https://developer.android.com/tools/bundletool>
- Il2CppDumper outputs/limits: <https://github.com/Perfare/Il2CppDumper>
- Il2CppInspector status/features: <https://github.com/djkaty/Il2CppInspector>
- ILSpy whole-project decompiler: <https://github.com/icsharpcode/ILSpy>
- Ghidra headless API: <https://ghidra.re/ghidra_docs/api/ghidra/app/util/headless/HeadlessAnalyzer.html>
- Vineflower: <https://github.com/Vineflower/vineflower>
- CFR: <https://github.com/leibnitz27/cfr>

---

## 12. Bước tiếp theo khi được phép code

Bản clean-room đã chạy được trên APK mẫu. Việc tiếp theo là hoàn tất/rà soát output
Cpp2IL + ILSpy, sửa mọi backend failure còn lại, bổ sung Ghidra/JDK 21 portable và tạo
coverage report theo method thay vì chỉ đếm file.

Đây là đường ngắn nhất tới một tool thật sự “đục được nhiều nhất” mà không nhầm dummy
DLL, source có warning hoặc pseudo-code với source gốc chính xác.
