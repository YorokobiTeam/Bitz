
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unity.VisualScripting;
using UnityEngine;
using UnityEngine.Networking;


static class FileUtils
{
    [Serializable]
    private sealed class BundledMapManifest
    {
        public BundledMapEntry[] maps;
    }

    [Serializable]
    private sealed class BundledMapEntry
    {
        public string file;
        public string identifier;
    }

    /// <summary>
    /// On Android/iOS player builds, swaps NAudioImporter (Windows-only) for MobileImporter at runtime
    /// so bundled song audio decodes without modifying .unity scenes.
    /// </summary>
    public static AudioImporter EnsurePlatformAudioImporter(MonoBehaviour host, AudioImporter existing)
    {
#if (UNITY_ANDROID || UNITY_IOS) && !UNITY_EDITOR
        if (existing is MobileImporter) return existing;
        var mobile = host.GetComponent<MobileImporter>();
        if (mobile == null) mobile = host.gameObject.AddComponent<MobileImporter>();
        return mobile;
#else
        return existing;
#endif
    }

    public static Task<string?> OpenFilePicker()
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        var completion = new TaskCompletionSource<string?>();
        var dialogThread = new Thread(() =>
        {
            try
            {
                using var fileDialog = new System.Windows.Forms.OpenFileDialog
                {
                    Filter = "Bitz Map Files (*.bitzmap)|*.bitzmap",
                    Title = "Open the beatmap file."
                };
                completion.TrySetResult(fileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                    ? fileDialog.FileName : null);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });
        dialogThread.SetApartmentState(ApartmentState.STA);
        dialogThread.IsBackground = true;
        dialogThread.Start();
        return completion.Task;
#else
        Debug.LogWarning("OpenFilePicker is only available on Windows desktop builds.");
        return Task.FromResult<string?>(null);
#endif
    }

    /// <summary>
    /// Extracts any bundled .bitzmap files listed in StreamingAssets/Maps/manifest.json into
    /// Constants.APPLICATION_DATA on first launch (works on both Android APKs and desktop).
    /// </summary>
    public static async Task EnsureBundledMapsInstalledAsync(AudioImporter importer)
    {
        try
        {
            var manifestBytes = await ReadStreamingMapAssetBytesAsync("manifest.json");
            if (manifestBytes == null || manifestBytes.Length == 0) return;

            var manifest = JsonUtility.FromJson<BundledMapManifest>(System.Text.Encoding.UTF8.GetString(manifestBytes));
            if (manifest?.maps == null || manifest.maps.Length == 0) return;

            if (!Directory.Exists(Constants.APPLICATION_DATA))
                Directory.CreateDirectory(Constants.APPLICATION_DATA);

            foreach (var entry in manifest.maps)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.file) || string.IsNullOrWhiteSpace(entry.identifier))
                    continue;

                var existingMapFile = Path.Join(Constants.APPLICATION_DATA, entry.identifier.Trim(), Constants.FILENAME_MAP);
                if (File.Exists(existingMapFile))
                    continue;

                var tempZipPath = Path.Join(Constants.APPLICATION_DATA, $"bundled_{Guid.NewGuid():N}.bitzmap");
                try
                {
                    var zipBytes = await ReadStreamingMapAssetBytesAsync(entry.file.Trim());
                    if (zipBytes == null || zipBytes.Length == 0)
                    {
                        Debug.LogWarning($"Bundled map '{entry.file}' could not be read from StreamingAssets.");
                        continue;
                    }
                    File.WriteAllBytes(tempZipPath, zipBytes);
                    await AddNewBitzMap(tempZipPath, importer, null);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"Failed to unpack bundled map '{entry.file}': {ex.Message}");
                }
                finally
                {
                    if (File.Exists(tempZipPath))
                    {
                        try { File.Delete(tempZipPath); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"Bundled map check failed: {ex.Message}");
        }
    }

    private static async Task<byte[]?> ReadStreamingMapAssetBytesAsync(string fileName)
    {
        var streamingRoot = Application.streamingAssetsPath;
        if (string.IsNullOrWhiteSpace(streamingRoot)) return null;

        // Android packages StreamingAssets inside the APK (jar:file://...), which must be read via UnityWebRequest.
        if (streamingRoot.Contains("://", StringComparison.Ordinal))
        {
            var url = streamingRoot.TrimEnd('/') + "/Maps/" + Uri.EscapeDataString(fileName);
            using var req = UnityWebRequest.Get(url);
            var op = req.SendWebRequest();
            var completion = new TaskCompletionSource<bool>();
            op.completed += _ => completion.TrySetResult(true);
            await completion.Task;
            if (req.result != UnityWebRequest.Result.Success)
            {
                Debug.LogWarning($"Could not read StreamingAssets map '{fileName}' ({req.error}).");
                return null;
            }
            return req.downloadHandler.data;
        }

        var localPath = Path.Combine(streamingRoot, "Maps", fileName);
        if (!File.Exists(localPath)) return null;
        return File.ReadAllBytes(localPath);
    }
    //public static void UnzipAllMaps(string path)
    //{

    //    if (!Directory.Exists(path))
    //    {
    //        Debug.LogError($"Directory {path} does not exist.");
    //        return;
    //    }
    //    DirectoryInfo dirInfo = new DirectoryInfo(path);
    //    var fileInfo = dirInfo.GetFiles();
    //    foreach (var file in fileInfo)
    //    {
    //        if (file.Extension != ".bitzmap")
    //        {
    //            Debug.LogWarning($"File {file.Name} is not a .bitzmap file, skipping.");
    //            continue;
    //        }
    //        try
    //        {
    //            AddNewBitzMap(file.FullName, null);
    //        }
    //        catch (Exception ex)
    //        {
    //            Debug.LogError($"Failed to load map {file.Name}: {ex.Message}");

    //        }
    //    }
    //}

    public async static Task<List<MapMetadataObject>?> LoadAllMaps(string path, AudioImporter importer)
    {

        if (!Directory.Exists(path))
        {
            Debug.Log($"Dir not found {path}");
            return new List<MapMetadataObject>();
        }
        var mapDir = Directory.GetDirectories(path);
        List<MapMetadataObject> availableMaps = new();
        foreach (var dir in mapDir)
        {
            var folderCheckResult = await ScanMapDirectory(dir, importer);
            if (!folderCheckResult.isValid) continue;

            availableMaps.Add(BeatUtils.CreateMapMetadata(folderCheckResult.mapData, folderCheckResult.backgroundImage, folderCheckResult.albumCoverImage));


        }
        return availableMaps;

    }
    public static Task<AudioClip> LoadAudio(string path, AudioImporter importer)
    {
        var promise = new TaskCompletionSource<AudioClip>();
        importer.Loaded += (clip) =>
        {
            if (clip != null)
            {
                promise.TrySetResult(clip);
            }
        };
        importer.Import(path);
        return promise.Task;
    }

    public static Texture2D LoadTexture2D(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            Texture2D texture = new(1, 1);
            if (ImageConversion.LoadImage(texture, bytes))
            {
                return texture;
            }
            throw new Exception("Texture can't be loaded");
        }
        catch (Exception ex)
        {
            Debug.LogError($"Error loading sprite from {path}: {ex.Message}");
            return null;
        }
    }
    public static Sprite LoadSprite(string path)
    {
        try
        {
            byte[] fileData = File.ReadAllBytes(path);
            Texture2D texture = new(1, 1);
            if (ImageConversion.LoadImage(texture, fileData))
            {
                return Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height), Vector2.zero);
            }
            Debug.LogError($"Failed to load sprite from {path}");
            return null;
        }
        catch (Exception ex)
        {
            Debug.LogError($"Error loading sprite from {path}: {ex.Message}");
            return null;
        }
    }
    public static async Task<bool> AddNewBitzmap(AudioImporter importer, IProgress<string>? progressCallback)
    {
        var path = await OpenFilePicker();
        if (string.IsNullOrEmpty(path)) return false;
        await AddNewBitzMap(path, importer, progressCallback);
        return true;
    }

    /// <summary>
    /// This function opens the bitzmap, reads and verify the content, then overrides the folder with bitzmap's data.
    /// </summary>
    /// <param name="path">Path of the .bitzmap file</param>
    /// <param name="progressCallback">Progress callback messages</param>
    public static async Task AddNewBitzMap(string path, AudioImporter importer, IProgress<string>? progressCallback)
    {
        var tempFolder = Path.Join(Constants.APPLICATION_DATA, "temp");
        try
        {
            if (!Directory.Exists(tempFolder)) Directory.CreateDirectory(tempFolder);

            Debug.Log("Extracting Bitzmap...");
            System.IO.Compression.ZipFile.ExtractToDirectory(path, tempFolder);

            var mapFolder = Path.Join(Constants.APPLICATION_DATA, BeatUtils.ReadBeatmap(Path.Join(tempFolder, Constants.FILENAME_MAP)).identifier);

            if (Directory.Exists(mapFolder))
            {
                Debug.Log("Deleting previous folder...");
                Directory.Delete(mapFolder, true);
            }
            Directory.CreateDirectory(mapFolder);

            Debug.Log("Moving files...");
            foreach (string fileName in Directory.GetFiles(tempFolder))
            {
                File.Move(fileName, Path.Join(mapFolder, Path.GetFileName(fileName)));
            }
            Debug.Log("Verifying content...");

            var scanResult = await ScanMapDirectory(mapFolder, importer);

            if (!scanResult.isValid)
            {
                Directory.Delete(mapFolder, true);
                throw new Exception("Invalid beatmap file given.");
            }

            Debug.Log("Done!");
            return;
        }
        catch (Exception e)
        {
            Debug.Log(e.Message);
            throw;
        }
        finally
        {
            if (Directory.Exists(tempFolder)) Directory.Delete(tempFolder, true);
        }


    }



    public static async Task<DirectoryScanResult> ScanMapDirectory(string directory, AudioImporter importer)
    {
        var dirFiles = Directory.GetFiles(directory);
        Debug.Log(importer);
        DirectoryScanResult directoryScanResult = new()
        {
            isValid = true,
            backgroundImage = null,
            albumCoverImage = null
        };
        if (!dirFiles.Contains(Path.Join(directory, Constants.FILENAME_MAP)))
        {
            directoryScanResult.isValid = false;
            return directoryScanResult;
        }
        try
        {
            directoryScanResult.mapData = BeatUtils.ReadBeatmap(Path.Join(directory, Constants.FILENAME_MAP)) ?? throw new Exception("Invalid beatmap file");
            //Debug.Log(directoryScanResult.mapData.musicFileName);
            //directoryScanResult.music = await LoadAudio(Path.Join(directory, directoryScanResult.mapData.musicFileName), importer);
        }
        catch (Exception e)
        {
            Debug.Log(e.Message);
            directoryScanResult.isValid = false;
        }

        if (dirFiles.Contains(Path.Join(directory, directoryScanResult.mapData.backgroundFileName))) directoryScanResult.backgroundImage = LoadTexture2D(Path.Join(directory, directoryScanResult.mapData.backgroundFileName));
        if (dirFiles.Contains(Path.Join(directory, directoryScanResult.mapData.albumCoverFileName))) directoryScanResult.albumCoverImage = LoadTexture2D(Path.Join(directory, directoryScanResult.mapData.albumCoverFileName));

        return directoryScanResult;
    }
}


public struct DirectoryScanResult
{
    public bool isValid;
    public BeatmapData mapData;
    public Texture2D? albumCoverImage;
    public Texture2D? backgroundImage;
}

