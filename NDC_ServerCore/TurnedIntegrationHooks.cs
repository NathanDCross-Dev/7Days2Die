using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace NdcServerCore
{
    public static class TurnedIntegrationHooks
    {
        private static readonly ConcurrentQueue<string> WebhookQueue =
            new ConcurrentQueue<string>();

        private static readonly ConcurrentDictionary<int, string> LastHazardByPlayer =
            new ConcurrentDictionary<int, string>();

        private static readonly HttpClient SharedHttp = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6)
        };

        private static string _webhookUrl = string.Empty;
        private static int _workerStarted;
        private static CancellationTokenSource _cts;

        public static void ConfigureDiscordWebhook(string webhookUrl)
        {
            _webhookUrl = webhookUrl ?? string.Empty;
            if (string.IsNullOrWhiteSpace(_webhookUrl)) return;

            if (Interlocked.Exchange(ref _workerStarted, 1) == 0)
            {
                _cts = new CancellationTokenSource();
                Task.Run(() => RunWebhookWorkerAsync(_cts.Token));
            }
        }

        public static void Shutdown()
        {
            if (_cts != null)
            {
                _cts.Cancel();
            }
        }

        public static void RecordHazardExposure(int playerEntityId, string hazardTag)
        {
            if (string.IsNullOrEmpty(hazardTag)) return;
            LastHazardByPlayer[playerEntityId] = hazardTag;
        }

        public static string ConsumeLastHazardTag(int playerEntityId)
        {
            if (LastHazardByPlayer.TryRemove(playerEntityId, out string tag))
            {
                return tag;
            }
            return string.Empty;
        }

        public static void EnqueueTurnedEvent(
            string playerName,
            TurnedVariantSelection selection,
            string hazardTag)
        {
            if (string.IsNullOrWhiteSpace(_webhookUrl) || selection == null) return;

            string safePlayer = EscapeJson(string.IsNullOrEmpty(playerName) ? "Survivor" : playerName);
            string safeVariant = EscapeJson(selection.DisplayName ?? "Turned Survivor");
            string safeTier = EscapeJson(selection.Tier.ToString());
            string hazardSuffix = string.IsNullOrEmpty(hazardTag)
                ? string.Empty
                : " | Hazard: " + EscapeJson(hazardTag);

            string content = safePlayer + " turned into " + safeVariant + " [" + safeTier + "]" + hazardSuffix;
            string payload = "{\"content\":\"" + content + "\"}";
            WebhookQueue.Enqueue(payload);
        }

                public static bool SummonOrRallyPetZombie(
            World world,
            EntityPlayer owner,
            string petClassName,
            string petDisplayName)
        {
            if (world == null || owner == null) return false;

            string chosen = string.IsNullOrEmpty(petClassName) ? "animalZombieDog" : petClassName;
            int classId = EntityClass.FromString(chosen);
            if (!EntityClass.list.ContainsKey(classId))
            {
                classId = EntityClass.FromString("animalZombieDog");
            }

            Vector3 spawnPos = new Vector3(owner.position.x + 1.2f, owner.position.y + 0.1f, owner.position.z);
            Entity created = EntityFactory.CreateEntity(classId, spawnPos);
            EntityAlive pet = created as EntityAlive;
            if (pet == null) return false;

            pet.bIsChunkObserver = false;
            pet.SetEntityName(string.IsNullOrEmpty(petDisplayName) ? owner.EntityName + "'s Pet" : petDisplayName);
            pet.factionId = owner.factionId;
            world.SpawnEntityInWorld(pet);
            return true;
        }


        public static void EnqueueGlobalChat(string senderName, string messageText)
        {
            if (string.IsNullOrWhiteSpace(_webhookUrl) || string.IsNullOrWhiteSpace(messageText)) return;

            string safeUser = EscapeJson(string.IsNullOrEmpty(senderName) ? "Survivor" : senderName);
            string safeText = EscapeJson(messageText);
            string payload = "{\"username\":\"" + safeUser
                + "\",\"content\":\"" + safeText
                + "\",\"allowed_mentions\":{\"parse\":[]}}";
            WebhookQueue.Enqueue(payload);
        }

        public static void EnqueueScoreboardPatch(string messageId, string boardMarkdown)
        {
            if (string.IsNullOrWhiteSpace(_webhookUrl) || string.IsNullOrWhiteSpace(messageId)) return;

            string safeContent = EscapeJson(boardMarkdown ?? "No active survivors.");
            string payload = "{\"username\":\"Woodbury News Radio\",\"content\":\""
                + safeContent
                + "\",\"allowed_mentions\":{\"parse\":[]}}";
            WebhookQueue.Enqueue("PATCH:" + messageId.Trim() + "|" + payload);
        }

        private static async Task RunWebhookWorkerAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (!WebhookQueue.TryDequeue(out string item))
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                    continue;
                }

                string targetUrl = _webhookUrl;
                string methodName = "POST";
                string bodyJson = item;

                if (item.StartsWith("PATCH:", StringComparison.Ordinal))
                {
                    int sep = item.IndexOf('|');
                    if (sep > 6)
                    {
                        string msgId = item.Substring(6, sep - 6);
                        bodyJson = item.Substring(sep + 1);
                        targetUrl = AppendMessagePath(_webhookUrl, msgId);
                        methodName = "PATCH";
                    }
                }

                await SendWithBackoffAsync(targetUrl, methodName, bodyJson, token).ConfigureAwait(false);
                await Task.Delay(350, token).ConfigureAwait(false);
            }
        }

        private static async Task SendWithBackoffAsync(
            string url,
            string methodName,
            string jsonBody,
            CancellationToken token)
        {
            for (int attempt = 0; 3 > attempt; attempt++)
            {
                try
                {
                    using (var request = new HttpRequestMessage(new HttpMethod(methodName), url))
                    {
                        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                        using (HttpResponseMessage response = await SharedHttp.SendAsync(request, token).ConfigureAwait(false))
                        {
                            if ((int)response.StatusCode == 429)
                            {
                                int waitMs = 1500;
                                if (response.Headers.RetryAfter != null && response.Headers.RetryAfter.Delta.HasValue)
                                {
                                    waitMs = Math.Max(500, (int)response.Headers.RetryAfter.Delta.Value.TotalMilliseconds);
                                }
                                await Task.Delay(waitMs, token).ConfigureAwait(false);
                                continue;
                            }
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    await Task.Delay(1000 * (attempt + 1), token).ConfigureAwait(false);
                }
            }
        }

        private static string AppendMessagePath(string webhookUrl, string messageId)
        {
            int queryIndex = webhookUrl.IndexOf('?');
            string basePart = queryIndex >= 0 ? webhookUrl.Substring(0, queryIndex) : webhookUrl;
            return basePart.TrimEnd('/') + "/messages/" + messageId;
        }

        private static string EscapeJson(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            var sb = new StringBuilder(raw.Length + 8);
            for (int i = 0; raw.Length > i; i++)
            {
                char ch = raw[i];
                if (ch == '\\') sb.Append("\\\\");
                else if (ch == '"') sb.Append("\\\"");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\t') sb.Append("\\t");
                else sb.Append(ch);
            }
            return sb.ToString();
        }
    }
}