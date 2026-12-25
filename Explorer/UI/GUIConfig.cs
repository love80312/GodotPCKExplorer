﻿using System;
using System.Collections.Generic;
using System.IO;
using GodotPCKExplorer.GlobalShared;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GodotPCKExplorer.UI
{
    class RecentFiles(string path, bool isEncrypted)
    {
        public string Path { get; set; } = path;
        public bool IsEncrypted { get; set; } = isEncrypted;
    }

    class GUIConfig
    {
        [JsonIgnore]
        public static GUIConfig Instance { get; private set; } = new();

        [JsonIgnore]
        static readonly string SaveFile = Path.Combine(GlobalConstants.AppDataPath, "settings.json");

        #region Packing

        public PCKVersion PackVersion { get; set; } = new PCKVersion(2, 4, 1, 1);
        public bool PackEmbedPCK { get; set; } = false;
        public string PackFolderPath { get; set; } = "";
        public string PackPathPrefix { get; set; } = "";
        public bool MatchCaseFilterPackingForm { get; set; } = false;
        public uint PackPCKAlignment { get; set; } = 16;
        public bool PackOnlyFiltered { get; set; } = false;
        public bool PackPreviewPaths { get; set; } = true;
        public bool PackPatchingEnabled { get; set; } = false;
        public string PackPatchingTarget { get; set; } = "";

        #region Encryption

        public bool PackEncryptPCK { get; set; } = false;
        public static string PackEncryptionKey { get; set; } = "";
        public bool PackEncryptIndex { get; set; } = false;
        public bool PackEncryptFiles { get; set; } = false;

        #endregion

        #endregion

        #region Extract

        public bool ExtractOverwrite { get; set; } = false;
        public bool ExtractCheckMD5 { get; set; } = true;
        public PCKExtractNoEncryptionKeyMode ExtractIfNoEncryptionKeyMode { get; set; } = PCKExtractNoEncryptionKeyMode.Cancel;

        #endregion

        #region Main Window

        public List<RecentFiles> MainFormRecentOpenedFiles { get; set; } = [];
        public bool MainFormMatchCaseFilter { get; set; } = false;
        public bool MainFormShowConsole { get; set; } = false;
        public string SkipVersion { get; set; } = "";
        public int MainFormWindowWidth { get; set; } = 1040;
        public int MainFormWindowHeight { get; set; } = 700;
        public int MainFormWindowX { get; set; } = int.MinValue;
        public int MainFormWindowY { get; set; } = int.MinValue;
        public bool MainFormWindowMaximized { get; set; } = false;
        public string MainFormUiFontName { get; set; } = "Microsoft JhengHei UI";
        public float MainFormUiFontSize { get; set; } = 12F;
        public int MainFormUiFontStyle { get; set; } = 0;
        public string MainFormGdreExecutablePath { get; set; } = "";

        // User-adjusted file-list column widths are stored in the portable settings file.
        // Missing values in older settings.json files keep these defaults automatically.
        public Dictionary<string, int> MainFormGridColumnWidths { get; set; } = new();
        public bool MainFormGridPathColumnManualWidth { get; set; } = false;
        public int MainFormGridHeaderHeight { get; set; } = 48;
        // Maps CSV exports produced by this app to their original PCK res:// source path.
        public Dictionary<string, string> MainFormTranslationCsvSourcePaths { get; set; } = new();

        #endregion

        #region Save/Load

        [JsonIgnore]
        readonly JsonSerializerOptions serializerOptions = new() { WriteIndented = true, IncludeFields = true };
        public void Save()
        {
            try
            {
                File.WriteAllText(SaveFile, JsonSerializer.Serialize(this, serializerOptions));
            }
            catch (Exception ex)
            {
                Program.Log(ex);
            }
        }

        private static void MigrateLegacySettingsOnce()
        {
            if (File.Exists(SaveFile))
                return;

            string legacyFile = Path.Combine(GlobalConstants.LegacyAppDataPath, "settings.json");
            if (!File.Exists(legacyFile))
                return;

            try
            {
                // Copy first and delete only after the portable copy is safely written.
                // The application never writes to the legacy profile path again.
                File.Copy(legacyFile, SaveFile, overwrite: false);
                try
                {
                    File.Delete(legacyFile);
                }
                catch (Exception cleanupException)
                {
                    Program.Log("已將設定搬移至程式資料夾，但無法刪除舊設定檔：" + cleanupException.Message);
                }
            }
            catch (Exception ex)
            {
                Program.Log("無法搬移舊設定檔，將使用程式資料夾中的預設設定。" + Environment.NewLine + ex);
            }
        }

        public static void Load()
        {
            try
            {
                MigrateLegacySettingsOnce();
                if (File.Exists(SaveFile))
                    Instance = JsonSerializer.Deserialize<GUIConfig>(File.ReadAllText(SaveFile)) ?? new();

                Instance ??= new();
                Instance.MainFormGridColumnWidths ??= new Dictionary<string, int>();
                Instance.MainFormTranslationCsvSourcePaths ??= new Dictionary<string, string>();

                // Re-save settings after loading so legacy plaintext encryption-key fields are
                // removed from the on-disk JSON. Encryption keys are no longer persisted.
                Instance.Save();
            }
            catch (Exception ex)
            {
                Program.Log(ex);
            }
        }

        #endregion
    }
}
