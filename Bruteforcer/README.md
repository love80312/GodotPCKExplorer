# PCK Bruteforcer（Windows x64）

PCK Bruteforcer 是 Godot PCK Explorer 專案的一部分，用於尋找 Godot PCK 封裝檔所使用的加密金鑰。

程式會逐一掃描執行檔中的位元組，嘗試將候選資料當作 PCK 加密金鑰，並持續測試，直到找到可成功開啟 PCK 的位元組序列（加密金鑰）。目前僅支援 **Godot 4**。

原作者曾以 2012 年的處理器測試，完整掃描 56 MB 的 EXE 約需 4 分鐘；若金鑰位置較早，也可能只需要數秒。實際耗時會因處理器、檔案大小與金鑰位置而異。此數據為原作者提供的測試紀錄，不代表本分支在所有硬體上的效能保證。

![操作介面](Images/screenshot_ui.png)

原作者也提到，另一種方式是透過記憶體分析或反組譯工具，尋找程式用來開啟 PCK 的加密金鑰位址；本工具採用逐位元組掃描方式，目標是降低對引擎版本與平台的依賴。原作者表示，改用此方法也促使其將應用程式移植至 `dotnet`，並修正了 `GodotPCKExplorer` 中影響處理時間的錯誤，將估計處理時間由約 `1:30:00` 降至 `4:00`。未來也可能結合此方法與反組譯工具中的特定位址搜尋。

原作者提供的補充影片：

https://github.com/DmitriySalnikov/GodotPCKExplorer/assets/7782218/d36c51cb-dc3c-462c-9e7b-2457daa559c2

## 執行環境

- 目標平台：Windows x64。
- 目標框架：.NET 10。
- 需要與主程式相同的原生元件：`mbedTLS\win_x64\mbedTLS_AES.dll`。

## 使用注意事項

請只對自己擁有或已獲授權分析的執行檔與 PCK 封裝檔使用。請留意，此工具會對輸入執行檔進行大量位元組掃描，執行時間會受到檔案大小與硬體效能影響。

## 下載

原作者提供的版本可從 [itch.io](https://dmitriysalnikov.itch.io/godot-pck-explorer) 下載，也可以自行從原始碼建置。本分支的建置與發佈目標為 Windows x64。
