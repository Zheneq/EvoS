using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using EvoS.Framework;
using log4net;
using Newtonsoft.Json.Linq;

namespace CentralServer.LobbyServer.Login;

public interface IPatchNotes
{
    /// <summary>Null if there are none, for the configured text to be shown instead.</summary>
    string Text { get; }
}

/// <summary>
/// The latest commits of the repository (<see cref="LobbyConfiguration.GetPatchNotesCommitsUrl"/>), asked for once, at
/// the first login.
/// </summary>
public class GithubPatchNotes : IPatchNotes
{
    private static readonly ILog log = LogManager.GetLogger(typeof(GithubPatchNotes));

    private readonly Lazy<string> _text = new(Fetch);

    public string Text => _text.Value;

    private static string Fetch()
    {
        if (string.IsNullOrEmpty(LobbyConfiguration.GetPatchNotesCommitsUrl()))
        {
            return null;
        }

        try
        {
            using HttpClient httpClient = new HttpClient();
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Evos/1.0)");
            var request = new HttpRequestMessage(HttpMethod.Get, LobbyConfiguration.GetPatchNotesCommitsUrl());
            var response = httpClient.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            string json = reader.ReadToEnd();
            JArray array = JArray.Parse(json);
            StringBuilder parsed = new StringBuilder();
            foreach (JObject obj in array)
            {
                string sha = obj["sha"].ToString();
                string author = obj["commit"]["author"]["name"].ToString();
                string message = obj["commit"]["message"].ToString();
                List<string> parts = message.Split('\n').ToList();
                string title = parts[0];
                parts.RemoveAt(0);
                message = String.Join('\n', parts);
                parsed.AppendLine($"<size=20>[{sha.Substring(0, 7)}] <color=#ff66ff>{author}</color></size>");
                parsed.AppendLine($"<size=30><b>{title}</b></size>");
                parsed.AppendLine($"{message}\n\n\n");
            }

            return parsed.ToString();
        }
        catch (Exception e)
        {
            log.Info($"Could not get github commits {e.Message}");
        }

        return null;
    }
}
