using Nekomata.Core.GuardianRecords;
using Xunit;

namespace Nekomata.Tests;

/// <summary>Credential files must never reach the database backup or web sync, nor be written back by a restore.</summary>
public sealed class StateFilePolicyTests
{
    private const string SpotifyToken = """{"AccessToken":"x","RefreshToken":"y","ExpiresAt":"2026-11-30T09:00:00+00:00"}""";

    [Fact]
    public void Spotify_token_is_refused_by_name_and_by_contents()
    {
        Assert.True(StateFilePolicy.IsCredentialName("spotify-token.json"));
        Assert.False(StateFilePolicy.MayBackUp("spotify-token.json", SpotifyToken));
        Assert.False(StateFilePolicy.MayRestore("spotify-token.json", SpotifyToken));
        // Renamed, it's still caught by what's in it.
        Assert.False(StateFilePolicy.MayBackUp("music.json", SpotifyToken));
        Assert.False(StateFilePolicy.MayRestore("music.json", SpotifyToken));
    }

    [Theory]
    [InlineData("""{"access_token":"a"}""")]
    [InlineData("""{"refresh_token":"a"}""")]
    [InlineData("""{"client_secret":"a"}""")]
    [InlineData("""{"ClientSecret":"a"}""")]
    [InlineData("""{"Password":"a"}""")]
    [InlineData("""{"apiKey":"a"}""")]
    [InlineData("""{"ConnectionString":"Host=x"}""")]
    [InlineData("""{"accounts":[{"name":"x","settings":{"idToken":"a"}}]}""")]
    [InlineData("""not json but "refresh_token": "a" """)]
    public void Credential_contents_are_refused_whatever_the_file_is_called(string content)
    {
        Assert.True(StateFilePolicy.ContainsCredential(content));
        Assert.False(StateFilePolicy.MayBackUp("anything.json", content));
        Assert.False(StateFilePolicy.MayRestore("anything.json", content));
    }

    [Theory]
    [InlineData("github-token.json")]
    [InlineData("client_secret.json")]
    [InlineData("msal-cache.json")]
    [InlineData("oauth.json")]
    [InlineData("session.json")]
    [InlineData("api-key.json")]
    [InlineData("saved-passwords.json")]
    public void Credential_names_are_refused(string name)
    {
        Assert.True(StateFilePolicy.IsCredentialName(name));
        Assert.False(StateFilePolicy.MayBackUp(name, "{}"));
        Assert.False(StateFilePolicy.MayRestore(name, "{}"));
    }

    [Theory]
    [InlineData("..\\guardian-settings.json")]
    [InlineData("../duties.json")]
    [InlineData("sub/duties.json")]
    [InlineData("C:duties.json")]
    [InlineData("duties.txt")]
    [InlineData("")]
    public void Only_plain_json_file_names_are_restored(string name) => Assert.False(StateFilePolicy.MayRestore(name, "{}"));

    [Theory]
    [InlineData("duties.json")]
    [InlineData("objectives.json")]
    [InlineData("suppliers.json")]
    [InlineData("guardian-settings.json")]
    [InlineData("autonomy.json")]
    [InlineData("autopilot.json")]
    [InlineData("learned-routes.json")]
    [InlineData("privacy-directory.json")]
    [InlineData("voice-settings.json")]
    [InlineData("teams-settings.json")]
    [InlineData("one-to-one-notes.json")]
    [InlineData("needs-you-keep.json")]
    [InlineData("halo-chase-email-links.json")]
    public void Guardian_own_files_still_back_up(string name)
    {
        Assert.False(StateFilePolicy.IsCredentialName(name));
        Assert.True(StateFilePolicy.MayBackUp(name, """{"Items":[{"Title":"Reset Sam's password","Notes":"token printer queue"}]}"""));
        Assert.True(StateFilePolicy.MayRestore(name, "[]"));
    }

    [Fact]
    public void Caches_are_not_backed_up_but_may_be_restored_as_before()
    {
        Assert.False(StateFilePolicy.MayBackUp("teams-seen.json", "[]"));
        Assert.True(StateFilePolicy.MayRestore("teams-seen.json", "[]"));
    }

    [Fact]
    public void Backup_candidates_never_include_credential_files_on_disk()
    {
        var folder = Path.Combine(Path.GetTempPath(), "nekomata-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "spotify-token.json"), SpotifyToken);
            File.WriteAllText(Path.Combine(folder, "my-oauth.json"), "{}");
            File.WriteAllText(Path.Combine(folder, "teams-seen.json"), "[]");
            File.WriteAllText(Path.Combine(folder, "empty.json"), "");
            File.WriteAllText(Path.Combine(folder, "duties.json"), "[]");
            File.WriteAllText(Path.Combine(folder, "objectives.json"), "[]");
            File.WriteAllText(Path.Combine(folder, "renamed.json"), SpotifyToken);
            Directory.CreateDirectory(Path.Combine(folder, "Authentication"));
            File.WriteAllText(Path.Combine(folder, "Authentication", "cache.json"), """{"refresh_token":"x"}""");

            var candidates = StateFilePolicy.BackupCandidates(folder).Select(f => f.Name).ToList();
            Assert.Equal(["duties.json", "objectives.json", "renamed.json"], candidates);

            // What the backup actually copies after reading each candidate: the renamed token is stopped by its contents.
            var copied = StateFilePolicy.BackupCandidates(folder)
                .Where(f => StateFilePolicy.MayBackUp(f.Name, File.ReadAllText(f.FullName))).Select(f => f.Name).ToList();
            Assert.Equal(["duties.json", "objectives.json"], copied);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Missing_folder_has_no_candidates() =>
        Assert.Empty(StateFilePolicy.BackupCandidates(Path.Combine(Path.GetTempPath(), "nekomata-none-" + Guid.NewGuid().ToString("N"))));
}
