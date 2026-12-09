using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SMS_Search.Models.Gs1;
using SMS_Search.Utils;

namespace SMS_Search.Services.Gs1
{
    public class Gs1Repository : IGs1Repository
    {
        private const string DictionaryUrl = "https://raw.githubusercontent.com/gs1/gs1-syntax-dictionary/master/gs1-syntax-dictionary.txt";
        private const string JsonLdUrl = "https://ref.gs1.org/ai/GS1_Application_Identifiers.jsonld";
        private readonly ILoggerService _logger;
        private readonly HttpClient _httpClient;
        private readonly System.Threading.SemaphoreSlim _initLock = new(1, 1);
        private List<Gs1AiDefinition>? _cachedDefinitions;

        public Gs1Repository(ILoggerService logger, HttpClient httpClient)
        {
            _logger = logger;
            _httpClient = httpClient;
        }

        private string GetCachePath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(baseDir, "gs1-dictionary.json");
        }

        public async Task<List<Gs1AiDefinition>> DownloadAndCacheAiDefinitionsAsync()
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
                _logger.LogInfo("Downloading GS1 syntax dictionary from {DictionaryUrl}...", DictionaryUrl);
                string content = await _httpClient.GetStringAsync(DictionaryUrl, cts.Token).ConfigureAwait(false);
                var definitions = await Task.Run(() => ParseDictionaryText(content)).ConfigureAwait(false);
                _logger.LogInfo("Successfully parsed {DefinitionCount} AI definitions from the syntax dictionary.", definitions.Count);

                try
                {
                    _logger.LogInfo("Downloading GS1 JSON-LD dictionary from {JsonLdUrl}...", JsonLdUrl);
                    string jsonLdContent = await _httpClient.GetStringAsync(JsonLdUrl, cts.Token).ConfigureAwait(false);
                    await Task.Run(() =>
                    {
                        using var document = JsonDocument.Parse(jsonLdContent);
                        if (document.RootElement.TryGetProperty("applicationIdentifiers", out var aisElement))
                        {
                            var descriptions = new Dictionary<string, string>();
                            var titles = new Dictionary<string, string>();
                            foreach (var aiElement in aisElement.EnumerateArray())
                            {
                                if (aiElement.TryGetProperty("applicationIdentifier", out var aiCodeElement))
                                {
                                    string aiCode = aiCodeElement.GetString() ?? "";
                                    if (string.IsNullOrEmpty(aiCode)) continue;

                                    if (aiElement.TryGetProperty("description", out var descElement))
                                    {
                                        string desc = descElement.GetString() ?? "";
                                        if (!string.IsNullOrEmpty(desc))
                                        {
                                            descriptions[aiCode] = desc;
                                        }
                                    }

                                    if (aiElement.TryGetProperty("title", out var titleElement))
                                    {
                                        string jsonTitle = titleElement.GetString() ?? "";
                                        if (!string.IsNullOrEmpty(jsonTitle))
                                        {
                                            titles[aiCode] = jsonTitle;
                                        }
                                    }
                                }
                            }

                            _logger.LogInfo("Extracted {DescriptionCount} descriptions from the JSON-LD dictionary.", descriptions.Count);

                            int matchedCount = 0;
                            foreach (var def in definitions)
                            {
                                if (descriptions.TryGetValue(def.Ai, out string? description))
                                {
                                    def.Description = description;
                                    matchedCount++;
                                }

                                if ((string.IsNullOrWhiteSpace(def.Title) ||
                                     def.Title.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) &&
                                    titles.TryGetValue(def.Ai, out string? jsonTitle))
                                {
                                    def.Title = jsonTitle;
                                }
                            }

                            _logger.LogInfo("Successfully matched {MatchedCount} descriptions to the parsed AI definitions.", matchedCount);
                        }
                        else
                        {
                            _logger.LogWarning("The JSON-LD dictionary did not contain an 'applicationIdentifiers' root property.");
                        }
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError("Failed to download or parse GS1 JSON-LD for descriptions. Continuing without enriched descriptions.", ex);
                }

                await Task.Run(() => EnsureRequiredAis(definitions)).ConfigureAwait(false);

                string json = await Task.Run(() => JsonSerializer.Serialize(definitions, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
                await File.WriteAllTextAsync(GetCachePath(), json).ConfigureAwait(false);

                _cachedDefinitions = definitions;
                _logger.LogInfo("Successfully downloaded, parsed, and cached {DefinitionCount} AI definitions.", definitions.Count);
                return definitions;
            }
            catch (Exception ex)
            {
                _logger.LogError("Failed to download and cache GS1 syntax dictionary.", ex);
                throw;
            }
        }

        public async Task<List<Gs1AiDefinition>> GetAiDefinitionsAsync()
        {
            if (_cachedDefinitions != null) return _cachedDefinitions;

            await _initLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_cachedDefinitions != null) return _cachedDefinitions;

                string cachePath = GetCachePath();
                if (File.Exists(cachePath))
                {
                    try
                    {
                        string json = await File.ReadAllTextAsync(cachePath).ConfigureAwait(false);
                        var loaded = await Task.Run(() =>
                        {
                            var parsed = JsonSerializer.Deserialize<List<Gs1AiDefinition>>(json);
                            if (parsed != null && parsed.Count > 0 && parsed.Exists(d => !string.IsNullOrEmpty(d.Description)))
                            {
                                EnsureRequiredAis(parsed);
                                return parsed;
                            }
                            return null;
                        }).ConfigureAwait(false);

                        if (loaded != null)
                        {
                            _cachedDefinitions = loaded;
                            return _cachedDefinitions;
                        }
                        else
                        {
                            _logger.LogInfo("Cached GS1 dictionary is empty or missing descriptions (likely an outdated cache). Forcing a refresh.");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError("Failed to read cached GS1 dictionary.", ex);
                    }
                }

                // Fallback: Download if not cached, corrupted, or outdated
                return await DownloadAndCacheAiDefinitionsAsync().ConfigureAwait(false);
            }
            finally
            {
                _initLock.Release();
            }
        }

        private void EnsureRequiredAis(List<Gs1AiDefinition> defs)
        {
            // Inject sub-AIs from resource
            try
            {
                string subPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "gs1-sub-dictionary.json");
                if (File.Exists(subPath))
                {
                    string json = File.ReadAllText(subPath);
                    var subDefs = JsonSerializer.Deserialize<List<Gs1AiDefinition>>(json);
                    if (subDefs != null)
                    {
                        foreach (var subDef in subDefs)
                        {
                            subDef.Ai = "└─"; // Mark as pseudo-AI
                            // If it already exists in the cache, we remove the old one so we can inject the fresh one
                            // which might contain new fields like ControlType or Options.
                            var existing = defs.Find(d => d.Title == subDef.Title);
                            if (existing != null)
                            {
                                defs.Remove(existing);
                            }
                            defs.Add(subDef);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Failed to load sub AI dictionary.", ex);
            }

            NormalizeKnownAiTitles(defs);
        }

        public static void NormalizeKnownAiTitles(List<Gs1AiDefinition> defs)
        {
            (string Ai, string Spec, string Title)[] knownDefaults =
            {
                ("8110", "X..70,couponcode", "Coupon Code"),
                ("8112", "X..70,couponposoffer", "Paperless Coupon")
            };

            foreach (var (ai, spec, defaultTitle) in knownDefaults)
            {
                var existing = defs.Find(d => d.Ai == ai);
                if (existing == null)
                {
                    defs.Add(CreateDefinition(ai, "?", spec, "", defaultTitle));
                }
                else if (string.IsNullOrWhiteSpace(existing.Title) ||
                         existing.Title.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                {
                    existing.Title = defaultTitle;
                }
            }
        }

        private List<Gs1AiDefinition> ParseDictionaryText(string text)
        {
            var defs = new List<Gs1AiDefinition>();
            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

            foreach (var line in lines)
            {
                if (line.StartsWith("#") || string.IsNullOrWhiteSpace(line)) continue;

                // Format: AI    Flags  Specification    Attributes   # Title
                // Example: 01   *?  N14,csum,gcppos2  ex=255,37 dlpkey=22,10,21|235  # GTIN
                var match = Regex.Match(line, @"^(\S+)\s+([\*!\?""\$%\&'\(\)\+,\-\./:;<=>@\[\\\]\^_`\{\|\}~]+)?\s+(\S+(?:\s+\[\S+\])?)\s*(.*?)(?:\s*#\s*(.*))?$");

                if (match.Success)
                {
                    string aiCode = match.Groups[1].Value.Trim();
                    string flags = match.Groups[2].Value.Trim();
                    string spec = match.Groups[3].Value.Trim();
                    string attr = match.Groups[4].Value.Trim();
                    string title = match.Groups[5].Success ? match.Groups[5].Value.Trim() : "Unknown";

                    // If it's a range like 3100-3105, we expand it
                    if (aiCode.Contains("-"))
                    {
                        var parts = aiCode.Split('-');
                        if (parts.Length == 2 && int.TryParse(parts[0], out int start) && int.TryParse(parts[1], out int end))
                        {
                            for (int i = start; i <= end; i++)
                            {
                                defs.Add(CreateDefinition(i.ToString($"D{parts[0].Length}"), flags, spec, attr, title));
                            }
                        }
                    }
                    else
                    {
                        defs.Add(CreateDefinition(aiCode, flags, spec, attr, title));
                    }
                }
            }

            EnsureRequiredAis(defs);

            return defs;
        }

        private static Gs1AiDefinition CreateDefinition(string aiCode, string flags, string spec, string attr, string title)
        {
            var def = new Gs1AiDefinition
            {
                Ai = aiCode,
                Flags = flags,
                Specification = spec,
                Attributes = attr,
                Title = title,
                IsVariableLength = false
            };

            // Parse spec for DataType, MinLength, MaxLength, and IsVariableLength
            // Example spec: "N14", "X..20", "N..6", "N13,csum..."
            var typeMatch = Regex.Match(spec, @"^([A-Z])(\.\.)?(\d+)");
            if (typeMatch.Success)
            {
                def.DataType = typeMatch.Groups[1].Value;
                def.IsVariableLength = typeMatch.Groups[2].Success;
                def.MaxLength = int.Parse(typeMatch.Groups[3].Value);
                def.MinLength = def.IsVariableLength ? 1 : def.MaxLength;
            }

            return def;
        }
    }
}
