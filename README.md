# Godot PCK Explorer（Windows x64）

Godot PCK Explorer 是 Godot Engine PCK 封裝檔的檢視與編輯工具，可瀏覽封裝內容、解壓檔案及建立新的封裝。支援 Godot 3 與 Godot 4，也提供 `PCK Bruteforcer` 工具。

## 功能

- **瀏覽**既有 PCK 檔案（一般 PCK 或嵌入式 PCK）。
- **解壓** PCK 封裝內的檔案。
- **建立**新的 PCK，或將資料夾封裝成 PCK 並嵌入其他檔案。
- **修補**既有 PCK，以資料夾中的檔案取代部分內容。
- **合併**既有 PCK 至其他檔案。
- **變更**既有 PCK 的版本。
- **擷取**完整的嵌入式 PCK。
- **移除**檔案中的嵌入式 PCK。
- **分割**含有嵌入式 PCK 的檔案，還原成兩個獨立檔案。
- 支援加密的 Godot 4 PCK。
- 上述功能也可透過命令列介面（CLI）執行，輸入 `GodotPCKExplorer.Console.exe -h` 可查看參數說明。
- 專案提供圖形介面（UI）與命令列（Console）版本；本分支的建置與發佈目標為 **Windows x64**。

PCK Explorer 也支援以 `user://` 為前綴的路徑。解壓時，`user://` 檔案會放在 `@@user@@` 資料夾中；建立 PCK 時，`@@user@@` 資料夾中的檔案會轉換為 `user://` 路徑。

Godot 4.4 起支援在 PCK 修補檔中標記要移除的檔案，本程式也支援此功能。具有 `Removal` 旗標的檔案，解壓時會在檔名加上 `.@@removal@@`；重新封裝時，程式會移除此尾碼並轉換為 `Removal` 旗標。

## 畫面預覽

![主視窗](Images/MainForm.png)

![建立 PCK 視窗](Images/CreatePack.png)

![建立 PCK 修補檔視窗](Images/CreatePackPatch.png)

![變更版本視窗](Images/ChangeVersion.png)

## 執行環境與建置

- 目標平台：Windows x64。
- 目標框架：.NET 10。
- 圖形介面使用 Windows Forms。
- CI 發佈採用 Self-contained 資料夾式部署，原生 AES DLL 保留在 `mbedTLS\win_x64\` 子目錄，不使用單一檔案或裁剪發佈。
- 從原始碼建置需要 .NET 10 SDK；WinForms 專案需要 Windows 建置環境。

> **Windows 版本相容性：** .NET 10 的官方支援作業系統範圍不包含一般版 Windows 10 Pro。Self-contained 發佈不會改變作業系統本身的支援狀態。若要在 Windows 10 Pro 執行，請先在目標電腦實際測試；正式部署請優先使用受 .NET 10 支援的 Windows 版本。

### 建置與測試

在 Windows、已安裝 .NET 10 SDK 的環境執行：

```powershell
dotnet restore .\GodotPCKExplorer.sln -p:PlatformTarget=x64
dotnet build .\GodotPCKExplorer.sln -c Release --no-restore -p:PlatformTarget=x64
dotnet test .\Tests\Tests.csproj -c Release --no-build -p:PlatformTarget=x64
```

發佈 Windows x64 命令列版本的範例：

```powershell
dotnet publish .\Explorer\Console\GodotPCKExplorer.Console.csproj -c Release -r win-x64 --self-contained true -p:PlatformTarget=x64 -p:PublishSingleFile=false -p:PublishTrimmed=false -o .\publish\Win64
```

GitHub Actions 的主要建置流程已調整為 Windows x64，會建置方案、執行回歸測試，並發佈 Explorer 與 Bruteforcer 的 UI／Console 版本。

## 安全注意事項

- 解壓時會拒絕絕對路徑、磁碟機路徑、目錄穿越、Windows 裝置保留名稱，以及經由符號連結或 junction 逃逸輸出目錄的路徑。
- AES 金鑰不會寫入程式日誌。
- PCK 索引長度、偏移位址、檔案大小與加密資料範圍會進行界限檢查。
- 請只處理自己擁有或已獲授權檢查的檔案。

## 支援原作者

<a href="https://boosty.to/dmitriysalnikov/donate"><img src="./Images/boosty.png" alt="Boosty" width="150"/></a>

<a href="#"><img src="./Images/USDT-TRC20.png" alt="USDT-TRC20" width="150"/></a>

**USDT-TRC20：** `TEw934PrsffHsAn5M63SoHYRuZo984EF6v`

## 下載

原作者提供的版本可從 [itch.io](https://dmitriysalnikov.itch.io/godot-pck-explorer) 或 [GitHub Releases](https://github.com/DmitriySalnikov/GodotPCKExplorer/releases/latest) 取得。本分支的修改版請以此分支建置產物為準。

## 原始專案

- [Godot Engine](https://godotengine.org/)
- [原始 Godot PCK Explorer 專案](https://github.com/DmitriySalnikov/GodotPCKExplorer)

## 授權

MIT License，詳見 [`LICENSE`](LICENSE)。
