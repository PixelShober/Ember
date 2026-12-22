namespace Ember.Core.Tests;

/// <summary>Muse Glimmer 1.5: Meta's sampling, own profiles, and the DFlash-2 drafter instead of an MTP head.</summary>
[Collection("language")]
public class GlimmerTests
{
    static ModelState Glimmer(string dir) =>
        Models.List(new UserSettings { ModelsDir = dir }, new TeamConfig()).Single(m => m.Id == "muse-glimmer-1.5");

    [Fact]
    public void Starts_with_metas_settings_and_the_drafter_where_the_profile_allows_it()
    {
        var dir = Directory.CreateTempSubdirectory("ember-glimmer-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf"), "GGUF");
            var model = Glimmer(dir);
            Assert.True(model.Downloaded);
            Assert.False(model.DrafterPresent);
            // Without the drafter's file the model still starts, only slower.
            Assert.DoesNotContain("--spec-type", LlamaCpp.ServerArgs(model, LlamaCpp.Profile("standard", model), 8080, ""));

            var drafter = Path.Combine(dir, "dflash-Muse-Glimmer-1.5-30B-Q4_K_M.gguf");
            File.WriteAllText(drafter, "GGUF");
            model = Glimmer(dir);
            Assert.True(model.DrafterPresent);
            var profile = LlamaCpp.Profile(new UserSettings(), model);
            Assert.Equal("standard", profile.Id);
            var args = LlamaCpp.ServerArgs(model, profile, 8080, "");
            string Next(string flag) => args[args.IndexOf(flag) + 1];
            Assert.Equal("131072", Next("-c"));
            Assert.Equal("q8_0", Next("-ctk"));
            Assert.Equal("99", Next("-ngl"));
            Assert.Equal("64", Next("--top-k"));
            Assert.Equal("{\"reasoning_effort\":\"high\"}", Next("--chat-template-kwargs"));
            Assert.Equal(drafter, Next("--spec-draft-model"));
            Assert.Equal("draft-dflash2", Next("--spec-type"));
            Assert.Equal("7", Next("--spec-draft-n-max"));

            // "max" is the way out when the drafter makes trouble.
            var max = LlamaCpp.ServerArgs(model, LlamaCpp.Profile("max", model), 8080, "");
            Assert.Equal("524288", max[max.IndexOf("-c") + 1]);
            Assert.DoesNotContain("--spec-draft-model", max);
            Assert.DoesNotContain("--spec-type", max);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Pi_only_offers_the_efforts_its_template_accepts()
    {
        var levels = Glimmer(@"C:\models").Thinking!.Levels;
        Assert.Null(levels["off"]);
        Assert.Null(levels["minimal"]);
        Assert.Equal(new[] { "low", "medium", "high", "xhigh" }, levels.Values.OfType<string>());
    }

    [Fact]
    public void Other_models_get_no_drafter() =>
        Assert.All(Models.List(new UserSettings { ModelsDir = @"C:\models" }, new TeamConfig()).Where(m => m.Id != "muse-glimmer-1.5"),
                   m => Assert.Null(m.DrafterPath));
}
