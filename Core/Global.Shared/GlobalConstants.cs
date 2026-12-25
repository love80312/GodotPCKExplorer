namespace GodotPCKExplorer.GlobalShared
{
    /// <summary>
    /// Paths used by all bundled applications. Persistent and temporary state is kept
    /// beside the executable so the application can be moved between drives.
    /// </summary>
    public static class GlobalConstants
    {
        public static readonly string ProjectName = "GodotPCKExplorer";
        public static readonly string AppDataPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Data");
        public static readonly string TempPath = System.IO.Path.Combine(AppDataPath, "Temp");
        public static readonly string RoamingProfilePath = System.IO.Path.Combine(AppDataPath, "Profile", "Roaming");
        public static readonly string LocalProfilePath = System.IO.Path.Combine(AppDataPath, "Profile", "Local");

        // Capture the old location before redirecting process-scoped profile variables.
        // It is used only to migrate the old settings.json once; no new files are written there.
        public static readonly string LegacyAppDataPath = System.IO.Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
            ProjectName);

        static GlobalConstants()
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppDataPath);
                System.IO.Directory.CreateDirectory(TempPath);
                System.IO.Directory.CreateDirectory(RoamingProfilePath);
                System.IO.Directory.CreateDirectory(LocalProfilePath);

                // Redirect this process and child tools (including GDRE) to portable folders.
                // Do not modify the machine/user environment outside this process.
                System.Environment.SetEnvironmentVariable("TEMP", TempPath, System.EnvironmentVariableTarget.Process);
                System.Environment.SetEnvironmentVariable("TMP", TempPath, System.EnvironmentVariableTarget.Process);
                System.Environment.SetEnvironmentVariable("TMPDIR", TempPath, System.EnvironmentVariableTarget.Process);
                System.Environment.SetEnvironmentVariable("APPDATA", RoamingProfilePath, System.EnvironmentVariableTarget.Process);
                System.Environment.SetEnvironmentVariable("LOCALAPPDATA", LocalProfilePath, System.EnvironmentVariableTarget.Process);
            }
            catch (System.Exception ex)
            {
                throw new System.InvalidOperationException(
                    $"無法在程式目錄建立可攜式資料夾：{AppDataPath}。請將整個程式資料夾移至可寫入的位置後再啟動。",
                    ex);
            }
        }
    }
}
