#!/usr/bin/dotnet run
#:package HedgeModManager.Steam@0.2.114
#:package dotenv.net@4.0.1
#:package Managed.System.Drawing@4.0.11

using System.Text.Json;
using System.Net.Http.Headers;
using HedgeModManager.Steam;
using System.Text.Json.Nodes;
using System.Drawing;
using dotenv.net;

DotEnv.Load();

var SteamGridDBApiKey = EnvironmentVariable("STEAMGRIDDB_API_KEY", "");
var SunshineRoot = EnvironmentVariable("SUNSHINE_ROOT", @"C:\Program Files\Sunshine");
var SunshineAppsConfigPath = EnvironmentVariable("SUNSHINE_APPS_CONFIG_PATH", Path.Combine(SunshineRoot, "config", "apps.json"));
var ThumbRoot = EnvironmentVariable("SUNSHINE_THUMB_ROOT", Path.Combine(SunshineRoot, "assets", "steam"));
var UseSteamThumbCache = EnvironmentVariable("USE_STEAM_THUMB_CACHE", "true").ToLower().Equals("true", StringComparison.OrdinalIgnoreCase);
var DryRun = false;

var Http = new HttpClient();

for (int i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg == "--dry")
    {
        DryRun = true;
    }
}

if (!File.Exists(SunshineAppsConfigPath))
{
    Console.WriteLine($"Sunshine apps config not found at {SunshineAppsConfigPath}.");
    return;
}

if (!DryRun)
{
    Directory.CreateDirectory(ThumbRoot);
}

if (!string.IsNullOrEmpty(SteamGridDBApiKey))
{
    var validKey = await TestGridDBApiKey();
    if (!validKey)
    {
        Console.WriteLine("SteamGridDB API key is invalid. Skipping thumbnail downloads.");
        SteamGridDBApiKey = string.Empty;
    }
}

var existingApps = new Dictionary<string, JsonNode>();
var sunshineConfig = JsonNode.Parse(File.ReadAllText(SunshineAppsConfigPath));
if (sunshineConfig == null)
{
    Console.WriteLine("Failed to parse Sunshine apps config.");
    return;
}

var apps = sunshineConfig["apps"] as JsonArray;
if (apps == null)
{
    apps = [];
    sunshineConfig["apps"] = apps;
}
else
{
    foreach (var app in apps)
    {
        var id = app?["appid"]?.ToString();
        if (!string.IsNullOrEmpty(id))
        {
            existingApps[id] = app!;
        }
    }
}

var locator = new SteamLocator();
var SteamRoot = locator.FindDefaultSteamLibrary();
if (string.IsNullOrEmpty(SteamRoot))
{
    Console.WriteLine("Failed to locate Steam library.");
    return;
}

var SteamLibraryCachePath = Path.Combine(SteamRoot, "appcache", "librarycache");
var games = locator.Locate();

foreach (var game in games)
{
    if (existingApps.ContainsKey(game.ID))
    {
        Console.WriteLine($"{game.Name} already exists in config, skipping...");
        continue;
    }

    Console.WriteLine($"Found steam game {game.Name}");
    try
    {
        await SaveThumbnail(game);
    }
    catch
    {
        Console.WriteLine($"Failed to save thumbnail for {game.Name}. Skipping...");
        continue;
    }
    apps.Add(AppConfig(game));
}

Console.WriteLine("Saving updated Sunshine apps config...");

if (!DryRun)
{
    File.WriteAllText(SunshineAppsConfigPath, sunshineConfig.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
}

Console.WriteLine("Done!");

JsonNode AppConfig(SteamGame game)
{
    var config = new JsonObject
    {
        ["name"] = game.Name,
        ["appid"] = game.ID,
        ["launcher"] = "steam",
        ["uuid"] = Guid.NewGuid().ToString().ToUpper(),
        ["detached"] = new JsonArray([$"steam://run/{game.ID}"])
    };

    var imagePath = Path.Combine(ThumbRoot, $"{game.ID}.png");
    if (File.Exists(imagePath))
    {
        config["image-path"] = imagePath;
    }
    return config;
}

async Task SaveThumbnail(SteamGame game)
{
    var hasThumb = File.Exists(Path.Combine(ThumbRoot, $"{game.ID}.png"));
    if (hasThumb)
    {
        Console.WriteLine($"Thumbnail for {game.Name} already exists, skipping download.");
        return;
    }

    var thumb = Array.Empty<byte>();
    var cachedThumbPath = Path.Combine(SteamLibraryCachePath, game.ID, "library_600x900.jpg");
    if (UseSteamThumbCache)
    {
        if (File.Exists(cachedThumbPath))
        {
            Console.WriteLine($"Using cached thumbnail for {game.Name}.");
            thumb = ConvertToPng(await File.ReadAllBytesAsync(cachedThumbPath));
        }
    }

    if (thumb.Length == 0 && !string.IsNullOrEmpty(SteamGridDBApiKey))
    {
        thumb = await GetGrid(game.ID);
    }

    if (thumb.Length == 0)
    {
        Console.WriteLine($"Warning: No thumbnail found for {game.Name}");
        return;
    }

    if (DryRun)
    {
        return;
    }

    var thumbPath = Path.Combine(ThumbRoot, $"{game.ID}.png");
    await File.WriteAllBytesAsync(thumbPath, thumb);
}

async Task<JsonArray> GetGrids(string appid)
{
    var response = await Http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"https://www.steamgriddb.com/api/v2/grids/steam/{appid}")
    {
        Headers =
        {
            Authorization = new AuthenticationHeaderValue("Bearer", SteamGridDBApiKey)
        }
    });

    response.EnsureSuccessStatusCode();

    var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    return json["data"] as JsonArray ?? [];
}

async Task<byte[]> GetGrid(string appid)
{
    Console.WriteLine($"Fetching grid for appid {appid}...");
    var grids = await GetGrids(appid);

    var imageUrl = grids[0]?["url"]?.ToString();
    if (string.IsNullOrEmpty(imageUrl))
        throw new Exception("No image URL found in the response.");

    var imageData = await Http.GetByteArrayAsync(imageUrl);

    // Convert to PNG if it's not already (unlikely, but just in case)
    imageData = ConvertToPng(imageData);

    return imageData;
}

byte[] ConvertToPng(byte[] imageData)
{
    if (imageData.Length > 4 && imageData[0] != '%' && imageData[1] != 'P' && imageData[2] != 'N' && imageData[3] != 'G')
    {
        var bitmap = new Bitmap(new MemoryStream(imageData));
        using var ms = new MemoryStream();
        bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    return imageData;
}

async Task<bool> TestGridDBApiKey()
{
    try
    {
        var grids = await GetGrids("480"); // Spacewar my beloved, never fails
        return grids.Count > 0;
    }
    catch
    {
        return false;
    }
}

string EnvironmentVariable(string name, string defaultValue)
{
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrEmpty(value) ? defaultValue : value.Trim();
}