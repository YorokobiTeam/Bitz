using System;
using System.IO;
using UnityEngine;

public static class Constants
{
    public static readonly string APPLICATION_DATA =
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
        Path.Join(Application.persistentDataPath, "Maps");
#else
        Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yorokobi",
            "Bitz"
        );
#endif
    public static readonly string CACHE_METADATA = Path.Join(APPLICATION_DATA, "cache", "metadata");
    public static readonly string CACHE_FILES = Path.Join(APPLICATION_DATA, "cache", "files");
    public static readonly string HISTORY_FILE = Path.Join(APPLICATION_DATA, "history.bitz.data");
    public static readonly string PREVIOUSLY_LOADED_MAPS = Path.Join(APPLICATION_DATA, "maps.bitz.data");


    public static readonly string FILENAME_MAP = "map.data";


    public static readonly string SUPABASE_URL = "https://lkirbjjcaminpbjemsuo.supabase.co";
    public static readonly string SUPABASE_ANON_KEY =
        "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6ImxraXJiampjYW1pbnBiamVtc3VvIiwicm9sZSI6ImFub24iLCJpYXQiOjE3NDg0MTIxMjQsImV4cCI6MjA2Mzk4ODEyNH0.nLORgC6joshVn_przF6AFzQRv9KinScq8Ph5GovWmQs";
}
