using System.Text.Json;
using System.Text.Json.Nodes;
using OpenClawTray.Services;

namespace OpenClaw.Tray.Tests;

public class ConfigEditorModelTests
{
    [Theory]
    [InlineData("optional.enabled", "optional")]
    [InlineData("optional", "optional")]
    [InlineData("optional.nested.value", "optional.nested")]
    [InlineData("rootValue", "")]
    [InlineData("optional.missing", null)]
    public void SearchResolvesTheSchemaSectionIndependentlyOfSavedValues(string path, string? expected)
    {
        using var schema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "optional":{"type":"object","properties":{
            "enabled":{"type":"boolean"},
            "nested":{"type":"object","properties":{"value":{"type":"string"}}}}},
          "rootValue":{"type":"string"}
        }}
        """);
        Assert.Equal(expected, ConfigEditorModel.ResolveSearchSection(schema.RootElement, path));
    }

    [Fact]
    public void CaptureSnapshot_UsesParsedRootAndBaseHash()
    {
        using var document = JsonDocument.Parse("""
        {
          "path": "/tmp/openclaw.json",
          "baseHash": "abc123",
          "parsed": {
            "gateway": {
              "reload": {
                "mode": "hybrid"
              }
            }
          }
        }
        """);

        var snapshot = ConfigEditorModel.CaptureSnapshot(document.RootElement);

        Assert.True(snapshot.HasRoot);
        Assert.Equal("abc123", snapshot.BaseHash);
        Assert.Equal("hybrid", snapshot.Root.GetProperty("gateway").GetProperty("reload").GetProperty("mode").GetString());
    }

    [Fact]
    public void ApplyChanges_UpdatesNestedValuesAndPreservesUnrelatedConfig()
    {
        using var document = JsonDocument.Parse("""
        {
          "gateway": {
            "reload": {
              "mode": "hybrid",
              "interval": 5
            }
          },
          "channels": {
            "slack": {
              "enabled": false
            }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["gateway.reload.mode"] = "manual",
                ["gateway.reload.interval"] = 10L,
                ["channels.slack.enabled"] = true,
            });

        Assert.Equal("manual", updated.GetProperty("gateway").GetProperty("reload").GetProperty("mode").GetString());
        Assert.Equal(10, updated.GetProperty("gateway").GetProperty("reload").GetProperty("interval").GetInt64());
        Assert.True(updated.GetProperty("channels").GetProperty("slack").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void ApplyRelativeChanges_OverlaysOnlySelectedSectionDrafts()
    {
        using var document = JsonDocument.Parse("""
        {
          "mode": "hybrid",
          "interval": 5
        }
        """);

        var updated = ConfigEditorModel.ApplyRelativeChanges(
            document.RootElement,
            "gateway.reload",
            new Dictionary<string, object?>
            {
                ["gateway.reload.mode"] = "manual",
                ["gateway.other.value"] = "ignored"
            });

        Assert.Equal("manual", updated.GetProperty("mode").GetString());
        Assert.Equal(5, updated.GetProperty("interval").GetInt32());
        Assert.False(updated.TryGetProperty("other", out _));
    }

    [Fact]
    public void ApplyChanges_AcceptsJsonElementArrayValues()
    {
        using var document = JsonDocument.Parse("""
        {
          "routes": []
        }
        """);
        using var routes = JsonDocument.Parse("""
        [
          { "name": "primary", "enabled": true }
        ]
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["routes"] = routes.RootElement.Clone(),
            });

        var route = updated.GetProperty("routes")[0];
        Assert.Equal("primary", route.GetProperty("name").GetString());
        Assert.True(route.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void ApplyChanges_IgnoresUnsupportedPlainObjectValues()
    {
        using var document = JsonDocument.Parse("""
        {
          "secret": "existing",
          "mode": "hybrid"
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["secret"] = new object(),
                ["mode"] = "manual",
            });

        Assert.Equal("existing", updated.GetProperty("secret").GetString());
        Assert.Equal("manual", updated.GetProperty("mode").GetString());
    }
    [Fact]
    public void FindUneditedRedactionSentinel_OmitsUntouchedRedactedSibling()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": { "signingSecret": "<redacted>", "enabled": true },
            "telegram": { "botToken": "old", "enabled": true }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.telegram.botToken"] = "new-token",
            });

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            new[] { "channels.telegram.botToken" },
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            updated,
            new[] { "channels.telegram.botToken" });

        Assert.Null(blocked);
        Assert.False(sent.GetProperty("channels").GetProperty("slack").TryGetProperty("signingSecret", out _));
        Assert.True(sent.GetProperty("channels").GetProperty("slack").GetProperty("enabled").GetBoolean());
        Assert.Equal("new-token", sent.GetProperty("channels").GetProperty("telegram").GetProperty("botToken").GetString());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_AllowsUserReplacedToken()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "telegram": { "botToken": "<redacted>", "enabled": true }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.telegram.botToken"] = "real-new-token",
            });

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            new[] { "channels.telegram.botToken" },
            document.RootElement);

        Assert.Null(blocked);
        Assert.Equal("real-new-token", updated.GetProperty("channels").GetProperty("telegram").GetProperty("botToken").GetString());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_IgnoresRedactedSubstring()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": { "label": "no redacted secrets here", "enabled": true }
          }
        }
        """);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            document.RootElement,
            Array.Empty<string>(),
            document.RootElement);

        Assert.Null(blocked);
    }

    [Theory]
    [InlineData("<redacted>")]
    [InlineData("*****")]
    public void FindUneditedRedactionSentinel_BlocksEditedValueThatIsStillTheSentinel(string replacement)
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "telegram": { "botToken": "<redacted>", "enabled": true }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.telegram.botToken"] = replacement,
            });

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            new[] { "channels.telegram.botToken" },
            document.RootElement);

        Assert.Equal("channels.telegram.botToken", blocked);
    }

    [Theory]
    [InlineData("***")]
    [InlineData("*****")]
    [InlineData("********")]
    [InlineData("<redacted>")]
    [InlineData("[REDACTED]")]
    [InlineData(" *** ")]
    public void FindUneditedRedactionSentinel_AllowsDirectOrdinaryMaskLiteral(string replacement)
    {
        using var document = JsonDocument.Parse("""
        { "messages": { "responsePrefix": "***" }, "enabled": true }
        """);
        var changes = new Dictionary<string, object?>
        {
            ["messages.responsePrefix"] = replacement,
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated, changes.Keys, document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            updated, changes.Keys, document.RootElement);

        Assert.Null(blocked);
        Assert.Equal(replacement, sent.GetProperty("messages").GetProperty("responsePrefix").GetString());
        Assert.True(sent.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_OmitsNoIdArrayWhenEditUsedTheUnindexedPath()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": { "accounts": [ { "token": "<redacted>" } ] }
          }
        }
        """);

        var edited = new[] { "channels.slack.accounts.token" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            document.RootElement,
            edited,
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            document.RootElement,
            edited);

        Assert.Null(blocked);
        Assert.False(sent.GetProperty("channels").GetProperty("slack").TryGetProperty("accounts", out _));
    }

    [Fact]
    public void FindUneditedRedactionSentinel_AllowsLiteralMaskInAnUntouchedArray()
    {
        using var document = JsonDocument.Parse("""
        {
          "labels": ["***", "public"],
          "channels": { "telegram": { "botToken": "old" } }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.telegram.botToken"] = "new-token",
            });

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            new[] { "channels.telegram.botToken" },
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            updated,
            new[] { "channels.telegram.botToken" });

        Assert.Null(blocked);
        Assert.Equal("***", sent.GetProperty("labels")[0].GetString());
        Assert.Equal("new-token", sent.GetProperty("channels").GetProperty("telegram").GetProperty("botToken").GetString());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_KeepsLiteralMaskStagedThroughParentObject()
    {
        using var stored = JsonDocument.Parse("""
        {
          "metadata": { "label": "before", "token": "<redacted>" }
        }
        """);
        using var updated = JsonDocument.Parse("""
        {
          "metadata": { "label": "***", "token": "<redacted>" }
        }
        """);
        var edited = new[] { "metadata" };

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated.RootElement,
            edited,
            stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            updated.RootElement,
            edited,
            stored.RootElement);

        Assert.Null(blocked);
        Assert.Equal("***", sent.GetProperty("metadata").GetProperty("label").GetString());
        Assert.False(sent.GetProperty("metadata").TryGetProperty("token", out _));
    }

    [Fact]
    public void FindUneditedRedactionSentinel_RefusesParentEditInsideNoIdArray()
    {
        using var stored = JsonDocument.Parse("""
        {
          "profiles": {
            "accounts": [ { "label": "old", "token": "<redacted>" } ]
          }
        }
        """);
        using var updated = JsonDocument.Parse("""
        {
          "profiles": {
            "accounts": [ { "label": "new", "token": "<redacted>" } ]
          }
        }
        """);
        var edited = new[] { "profiles" };

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated.RootElement,
            edited,
            stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            updated.RootElement,
            edited,
            stored.RootElement);

        Assert.Equal("profiles.accounts[0].token", blocked);
        Assert.Equal("new", sent.GetProperty("profiles").GetProperty("accounts")[0].GetProperty("label").GetString());
        Assert.True(sent.GetProperty("profiles").GetProperty("accounts")[0].TryGetProperty("token", out _));
    }

    [Fact]
    public void ApplyChanges_ParentObjectEdit_KeepsAccountRenameOrRefusesIt()
    {
        using var stored = JsonDocument.Parse("""
        {"profiles":{"accounts":[{"token":"<redacted>","label":"desk"}]}}
        """);
        using var staged = JsonDocument.Parse("""
        {"accounts":[{"token":"<redacted>","label":"renamed"}]}
        """);
        var updated = ConfigEditorModel.ApplyChanges(
            stored.RootElement,
            new Dictionary<string, object?> { ["profiles"] = staged.RootElement.Clone() });
        var edited = new[] { "profiles" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited, stored.RootElement);

        Assert.Equal("profiles.accounts[0].token", blocked);
        Assert.True(sent.GetProperty("profiles").TryGetProperty("accounts", out var accounts));
        Assert.Equal("renamed", accounts[0].GetProperty("label").GetString());
        Assert.Equal("<redacted>", accounts[0].GetProperty("token").GetString());
    }

    [Fact]
    public void ApplyChanges_ParentObjectEdit_KeepsNewlyEnteredOrdinaryMask()
    {
        using var stored = JsonDocument.Parse("""{"metadata":{"label":"before"}}""");
        using var staged = JsonDocument.Parse("""{"label":"***"}""");
        var updated = ConfigEditorModel.ApplyChanges(
            stored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = staged.RootElement.Clone() });
        var edited = new[] { "metadata" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited, stored.RootElement);

        Assert.Null(blocked);
        Assert.Equal("***", sent.GetProperty("metadata").GetProperty("label").GetString());
    }

    [Fact]
    public void ApplyChanges_ParentObjectEdit_RefusesNewlyEnteredCredentialMask()
    {
        using var stored = JsonDocument.Parse("""{"metadata":{"token":"before"}}""");
        using var staged = JsonDocument.Parse("""{"token":"***"}""");
        var updated = ConfigEditorModel.ApplyChanges(
            stored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = staged.RootElement.Clone() });
        var edited = new[] { "metadata" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited, stored.RootElement);

        Assert.Equal("metadata.token", blocked);
        Assert.Equal("***", sent.GetProperty("metadata").GetProperty("token").GetString());
    }

    [Fact]
    public void ApplyChanges_ParentObjectEdit_KeepsChangedMaskLiteral()
    {
        using var stored = JsonDocument.Parse("""{"metadata":{"label":"***"}}""");
        using var staged = JsonDocument.Parse("""{"label":"*****"}""");
        var updated = ConfigEditorModel.ApplyChanges(
            stored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = staged.RootElement.Clone() });
        var edited = new[] { "metadata" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited, stored.RootElement);

        Assert.Null(blocked);
        Assert.Equal("*****", sent.GetProperty("metadata").GetProperty("label").GetString());
    }

    [Fact]
    public void ApplyChanges_ParentObjectEdit_KeepsSpacingAndCaseAroundALoadedMask()
    {
        using var spacedStored = JsonDocument.Parse("""{"metadata":{"label":"***"}}""");
        using var spacedStaged = JsonDocument.Parse("""{"label":" *** "}""");
        var spacedUpdated = ConfigEditorModel.ApplyChanges(
            spacedStored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = spacedStaged.RootElement.Clone() });
        var edited = new[] { "metadata" };
        var spacedBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            spacedUpdated,
            edited,
            spacedStored.RootElement);
        var spacedSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            spacedUpdated,
            edited,
            spacedStored.RootElement);
        Assert.Null(spacedBlocked);
        Assert.Equal(" *** ", spacedSent.GetProperty("metadata").GetProperty("label").GetString());

        using var caseStored = JsonDocument.Parse("""{"metadata":{"label":"[REDACTED]"}}""");
        using var caseStaged = JsonDocument.Parse("""{"label":"[redacted]"}""");
        var caseUpdated = ConfigEditorModel.ApplyChanges(
            caseStored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = caseStaged.RootElement.Clone() });
        var caseBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            caseUpdated,
            edited,
            caseStored.RootElement);
        var caseSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            caseUpdated,
            edited,
            caseStored.RootElement);
        Assert.Null(caseBlocked);
        Assert.Equal("[redacted]", caseSent.GetProperty("metadata").GetProperty("label").GetString());

        using var tokenStored = JsonDocument.Parse("""{"metadata":{"token":"***"}}""");
        using var tokenStaged = JsonDocument.Parse("""{"token":" *** "}""");
        var tokenUpdated = ConfigEditorModel.ApplyChanges(
            tokenStored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = tokenStaged.RootElement.Clone() });
        var tokenBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            tokenUpdated,
            edited,
            tokenStored.RootElement);
        var tokenSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            tokenUpdated,
            edited,
            tokenStored.RootElement);
        Assert.Equal("metadata.token", tokenBlocked);
        Assert.Equal(" *** ", tokenSent.GetProperty("metadata").GetProperty("token").GetString());
    }

    [Fact]
    public void ApplyChanges_ParentObjectEdit_RefusesChangedCredentialMask()
    {
        using var stored = JsonDocument.Parse("""{"metadata":{"token":"***"}}""");
        using var staged = JsonDocument.Parse("""{"token":"*****"}""");
        var updated = ConfigEditorModel.ApplyChanges(
            stored.RootElement,
            new Dictionary<string, object?> { ["metadata"] = staged.RootElement.Clone() });
        var edited = new[] { "metadata" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited, stored.RootElement);

        Assert.Equal("metadata.token", blocked);
        Assert.Equal("*****", sent.GetProperty("metadata").GetProperty("token").GetString());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_AllowsLiteralMaskInANonSecretField()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": { "label": "hello", "enabled": true }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.slack.label"] = "***",
            });

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            new[] { "channels.slack.label" },
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            updated,
            new[] { "channels.slack.label" });

        Assert.Null(blocked);
        Assert.Equal("***", sent.GetProperty("channels").GetProperty("slack").GetProperty("label").GetString());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_OmitsUntouchedArrayApiKeyButKeepsSiblingMask()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "enabled": false,
              "accounts": [ { "label": "<redacted>", "token": "<redacted>", "apiKey": "<redacted>", "api_key": "<redacted>" } ]
            }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.slack.enabled"] = true,
            });
        var edited = new[] { "channels.slack.enabled" };

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            edited,
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited);

        Assert.Null(blocked);
        Assert.True(sent.GetProperty("channels").GetProperty("slack").GetProperty("enabled").GetBoolean());
        Assert.False(sent.GetProperty("channels").GetProperty("slack").TryGetProperty("accounts", out _));

        using var siblingOnly = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "accounts": [ { "label": "<redacted>" } ]
            }
          }
        }
        """);

        var siblingBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            siblingOnly.RootElement,
            Array.Empty<string>(),
            siblingOnly.RootElement);
        var siblingSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            siblingOnly.RootElement,
            Array.Empty<string>());

        Assert.Null(siblingBlocked);
        Assert.Equal(
            "<redacted>",
            siblingSent.GetProperty("channels").GetProperty("slack").GetProperty("accounts")[0].GetProperty("label").GetString());

        using var snake = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "accounts": [ { "note": "<redacted>", "api_key": "<redacted>" } ]
            }
          }
        }
        """);

        var snakeBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            snake.RootElement,
            Array.Empty<string>(),
            snake.RootElement);
        var snakeSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            snake.RootElement,
            Array.Empty<string>());

        Assert.Null(snakeBlocked);
        Assert.False(snakeSent.GetProperty("channels").GetProperty("slack").TryGetProperty("accounts", out _));
    }

    [Fact]
    public void FindUneditedRedactionSentinel_OmitsUntouchedArrayPrivateKey()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "enabled": false,
              "accounts": [ { "label": "<redacted>", "privateKey": "<redacted>" } ]
            }
          }
        }
        """);

        var updated = ConfigEditorModel.ApplyChanges(
            document.RootElement,
            new Dictionary<string, object?>
            {
                ["channels.slack.enabled"] = true,
            });
        var edited = new[] { "channels.slack.enabled" };

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated,
            edited,
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, edited);

        Assert.Null(blocked);
        Assert.True(sent.GetProperty("channels").GetProperty("slack").GetProperty("enabled").GetBoolean());
        Assert.False(sent.GetProperty("channels").GetProperty("slack").TryGetProperty("accounts", out _));

        using var cased = JsonDocument.Parse("""
        {
          "accounts": [ { "PrivateKey": "<redacted>", "title": "<redacted>" } ]
        }
        """);

        var casedBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            cased.RootElement,
            Array.Empty<string>(),
            cased.RootElement);
        var casedSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            cased.RootElement,
            Array.Empty<string>());

        Assert.Null(casedBlocked);
        Assert.False(casedSent.TryGetProperty("accounts", out _));
    }

    [Fact]
    public void FindUneditedRedactionSentinel_BlocksEditedArrayCredentialThatIsStillTheSentinel()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "accounts": [ { "apiKey": "<redacted>", "privateKey": "<redacted>", "label": "desk" } ]
            }
          }
        }
        """);

        var edited = new[] { "channels.slack.accounts[0].apiKey", "channels.slack.accounts[0].privateKey" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            document.RootElement,
            edited,
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(document.RootElement, edited);

        Assert.Equal("channels.slack.accounts[0].apiKey", blocked);
        var account = sent.GetProperty("channels").GetProperty("slack").GetProperty("accounts")[0];
        Assert.Equal("<redacted>", account.GetProperty("apiKey").GetString());
        Assert.Equal("<redacted>", account.GetProperty("privateKey").GetString());
        Assert.Equal("desk", account.GetProperty("label").GetString());
    }

    [Fact]
    public void FindUneditedRedactionSentinel_BlocksIndexedEditInsideNoIdArray()
    {
        using var document = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "accounts": [ { "token": "<redacted>", "label": "renamed" } ]
            }
          }
        }
        """);

        var edited = new[] { "channels.slack.accounts[0].label" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            document.RootElement,
            edited,
            document.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(document.RootElement, edited);

        Assert.Equal("channels.slack.accounts[0].token", blocked);
        var account = sent.GetProperty("channels").GetProperty("slack").GetProperty("accounts")[0];
        Assert.Equal("<redacted>", account.GetProperty("token").GetString());
        Assert.Equal("renamed", account.GetProperty("label").GetString());

        var cased = ConfigEditorModel.FindUneditedRedactionSentinel(
            document.RootElement,
            new[] { "Channels.Slack.Accounts[0].Label" },
            document.RootElement);
        Assert.Equal("channels.slack.accounts[0].token", cased);
    }

    [Fact]
    public void FindUneditedRedactionSentinel_OmitsOutermostNoIdArrayAndKeepsIdKeyedFields()
    {
        using var outer = JsonDocument.Parse("""
        {
          "enabled": true,
          "groups": [ { "accounts": [ { "id": "acct-1", "token": "<redacted>" } ] } ]
        }
        """);
        var outerEdited = new[] { "enabled" };
        var outerBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            outer.RootElement,
            outerEdited,
            outer.RootElement);
        var outerSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(outer.RootElement, outerEdited);

        Assert.Null(outerBlocked);
        Assert.True(outerSent.GetProperty("enabled").GetBoolean());
        Assert.False(outerSent.TryGetProperty("groups", out _));

        using var inner = JsonDocument.Parse("""
        {
          "groups": [ {
            "id": "g1",
            "name": "new",
            "accounts": [ { "token": "<redacted>", "label": "desk" } ]
          } ]
        }
        """);
        var innerEdited = new[] { "groups[0].name" };
        var innerBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            inner.RootElement,
            innerEdited,
            inner.RootElement);
        var innerSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(inner.RootElement, innerEdited);

        Assert.Null(innerBlocked);
        var group = innerSent.GetProperty("groups")[0];
        Assert.Equal("g1", group.GetProperty("id").GetString());
        Assert.Equal("new", group.GetProperty("name").GetString());
        Assert.False(group.TryGetProperty("accounts", out _));

        using var mixed = JsonDocument.Parse("""
        {
          "enabled": true,
          "accounts": [
            { "id": "acct-1", "token": "<redacted>" },
            { "token": "<redacted>" }
          ]
        }
        """);
        var mixedSent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            mixed.RootElement,
            new[] { "enabled" });
        Assert.False(mixedSent.TryGetProperty("accounts", out _));
    }

    [Fact]
    public void NoIdArray_RefusesIndexedEditAndAcceptsUnrelatedSave()
    {
        using var stored = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "enabled": false,
              "accounts": [ { "token": "stored-secret", "label": "desk" } ]
            }
          }
        }
        """);
        using var unrelated = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "enabled": true,
              "accounts": [ { "token": "<redacted>", "label": "desk" } ]
            }
          }
        }
        """);
        var unrelatedEdited = new[] { "channels.slack.enabled" };
        var unrelatedBlocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            unrelated.RootElement,
            unrelatedEdited,
            stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            unrelated.RootElement,
            unrelatedEdited,
            stored.RootElement);

        Assert.Null(unrelatedBlocked);
        Assert.False(sent.GetProperty("channels").GetProperty("slack").TryGetProperty("accounts", out _));
        var accepted = GatewayArrayPatch.Apply(stored.RootElement, sent);
        Assert.Null(accepted.Error);
        Assert.Equal(
            "stored-secret",
            accepted.Merged["channels"]!["slack"]!["accounts"]![0]!["token"]!.GetValue<string>());
        Assert.True(accepted.Merged["channels"]!["slack"]!["enabled"]!.GetValue<bool>());

        using var indexed = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "enabled": false,
              "accounts": [ { "token": "<redacted>", "label": "renamed" } ]
            }
          }
        }
        """);
        var indexedEdited = new[] { "channels.slack.accounts[0].label" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            indexed.RootElement,
            indexedEdited,
            stored.RootElement);
        Assert.Equal("channels.slack.accounts[0].token", blocked);

        using var stripped = JsonDocument.Parse("""
        {
          "channels": {
            "slack": {
              "enabled": false,
              "accounts": [ { "label": "renamed" } ]
            }
          }
        }
        """);
        var rejected = GatewayArrayPatch.Apply(stored.RootElement, stripped.RootElement);
        Assert.NotNull(rejected.Error);
        Assert.Contains(
            "config.patch would remove entries from array path(s): channels.slack.accounts",
            rejected.Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void IdKeyedArray_OmitsCredentialFieldAndGatewayKeepsStoredSecret()
    {
        using var stored = JsonDocument.Parse("""
        {
          "enabled": false,
          "accounts": [ { "id": "acct-1", "token": "stored-secret", "label": "desk" } ]
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "enabled": true,
          "accounts": [ { "id": "acct-1", "token": "<redacted>", "label": "desk" } ]
        }
        """);
        var edited = new[] { "enabled" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement,
            edited,
            stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement,
            edited,
            stored.RootElement);

        Assert.Null(blocked);
        var sentAccount = sent.GetProperty("accounts")[0];
        Assert.Equal("acct-1", sentAccount.GetProperty("id").GetString());
        Assert.Equal("desk", sentAccount.GetProperty("label").GetString());
        Assert.False(sentAccount.TryGetProperty("token", out _));

        var accepted = GatewayArrayPatch.Apply(stored.RootElement, sent);
        Assert.Null(accepted.Error);
        Assert.Equal("stored-secret", accepted.Merged["accounts"]![0]!["token"]!.GetValue<string>());
        Assert.Equal("desk", accepted.Merged["accounts"]![0]!["label"]!.GetValue<string>());
        Assert.True(accepted.Merged["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void IdKeyedArray_ReorderUnderParentEdit_KeepsEachStoredSecret()
    {
        using var stored = JsonDocument.Parse("""
        {
          "accounts": [
            { "id": "acct-a", "token": "secret-a", "label": "one" },
            { "id": "acct-b", "token": "secret-b", "label": "two" }
          ]
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "accounts": [
            { "id": "acct-b", "token": "<redacted>", "label": "two" },
            { "id": "acct-a", "token": "<redacted>", "label": "renamed" }
          ]
        }
        """);
        var edited = new[] { "accounts" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);
        Assert.Equal("accounts[0].token", blocked);
        Assert.Equal("<redacted>", sent.GetProperty("accounts")[0].GetProperty("token").GetString());
        Assert.Equal("renamed", sent.GetProperty("accounts")[1].GetProperty("label").GetString());
    }

    [Fact]
    public void IdKeyedArray_ChangedTokenToMask_IsRefusedAndKeepsTheDraft()
    {
        using var stored = JsonDocument.Parse("""
        { "accounts": [ { "id": "desk", "token": "before" } ] }
        """);
        using var editor = JsonDocument.Parse("""
        { "accounts": [ { "id": "desk", "token": "***" } ] }
        """);
        var edited = new[] { "accounts" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Equal("accounts[0].token", blocked);
        Assert.Equal("***", sent.GetProperty("accounts")[0].GetProperty("token").GetString());
    }

    // Gateway writes a replacePaths list exactly as sent, then restores the native masks it holds.
    // A credential key left out of that list would delete the stored secret.
    [Theory]
    [InlineData(
        """{ "chat": { "botToken": "__OPENCLAW_REDACTED__", "accounts": [ { "id": "a", "token": "__OPENCLAW_REDACTED__" }, { "id": "b", "token": "__OPENCLAW_REDACTED__" } ] } }""",
        "chat.accounts",
        """[ { "id": "a", "token": "__OPENCLAW_REDACTED__" } ]""",
        "chat.accounts")]
    [InlineData(
        """{ "chat": { "botToken": "__OPENCLAW_REDACTED__", "agents": [ { "id": "main", "accounts": [ { "id": "a", "token": "__OPENCLAW_REDACTED__" }, { "id": "b", "token": "__OPENCLAW_REDACTED__" } ] } ] } }""",
        "chat.agents",
        """[ { "id": "main", "accounts": [ { "id": "a", "token": "__OPENCLAW_REDACTED__" } ] } ]""",
        "chat.agents[].accounts")]
    public void PrepareSave_ReplacedList_KeepsUntouchedMasksForGatewayToRestore(
        string config, string path, string draft, string replacePath)
    {
        using var document = JsonDocument.Parse(config);
        using var list = JsonDocument.Parse(draft);
        var changes = new Dictionary<string, object?> { [path] = list.RootElement.Clone() };

        var plan = ConfigEditorModel.PrepareSave(document.RootElement, changes, null);
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            plan.Updated, changes.Keys, document.RootElement, plan.ReplacePaths);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            plan.Updated, changes.Keys, document.RootElement, plan.ReplacePaths);

        Assert.Equal([replacePath], plan.ReplacePaths);
        Assert.Empty(plan.ShiftedRedactions);
        Assert.Null(blocked);
        var kept = replacePath.Contains("[]", StringComparison.Ordinal)
            ? sent.GetProperty("chat").GetProperty("agents")[0].GetProperty("accounts")[0]
            : sent.GetProperty("chat").GetProperty("accounts")[0];
        Assert.Equal("a", kept.GetProperty("id").GetString());
        Assert.Equal("__OPENCLAW_REDACTED__", kept.GetProperty("token").GetString());
        // Outside the replaced list, an untouched mask is still left out and Gateway keeps the secret.
        Assert.False(sent.GetProperty("chat").TryGetProperty("botToken", out _));
    }

    [Fact]
    public void PrepareSave_ReplacedListWithLegacyPlaceholder_IsRefused()
    {
        using var document = JsonDocument.Parse("""
        { "chat": { "accounts": [ { "id": "a", "token": "***" }, { "id": "b", "token": "***" } ] } }
        """);
        using var list = JsonDocument.Parse("""[ { "id": "a", "token": "***" } ]""");
        var changes = new Dictionary<string, object?> { ["chat.accounts"] = list.RootElement.Clone() };

        var plan = ConfigEditorModel.PrepareSave(document.RootElement, changes, null);
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            plan.Updated, changes.Keys, document.RootElement, plan.ReplacePaths);

        // A replaced list cannot leave the placeholder out, and Gateway would store "***" as the token.
        Assert.Equal(["chat.accounts"], plan.ReplacePaths);
        Assert.Equal("chat.accounts[0].token", blocked);
    }

    // Gateway matches replacePaths exactly, so a sibling key that differs only by case is still merged by id.
    [Fact]
    public void ReplacedList_CaseDistinctSiblingIsStillMergedById()
    {
        using var stored = JsonDocument.Parse("""
        { "providers": { "Foo": { "accounts": [ { "id": "a" }, { "id": "b" } ] }, "foo": { "accounts": [ { "id": "c", "token": "***" } ] } } }
        """);
        using var editor = JsonDocument.Parse("""
        { "providers": { "Foo": { "accounts": [ { "id": "a" } ] }, "foo": { "accounts": [ { "id": "c", "token": "***" } ] } } }
        """);
        var edited = new[] { "providers.Foo.accounts" };
        string[] replacePaths = ["providers.Foo.accounts"];

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement, replacePaths);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement, replacePaths);

        Assert.Null(blocked);
        var sibling = sent.GetProperty("providers").GetProperty("foo").GetProperty("accounts")[0];
        Assert.Equal("c", sibling.GetProperty("id").GetString());
        Assert.False(sibling.TryGetProperty("token", out _));
    }

    // Gateway leaves an environment reference unmasked. A direct edit gets the same refusal as a parent edit.
    [Theory]
    [InlineData("botToken", "${TELEGRAM_BOT_TOKEN}", false)]
    [InlineData("botToken", "old-token", false)]
    [InlineData("private_key", "${PRIVATE_KEY}", false)]
    [InlineData("private_key", "${PRIVATE_KEY}", true)]
    [InlineData("encrypt_key", "${ENCRYPT_KEY}", false)]
    [InlineData("serviceAccount", "${GOOGLE_SERVICE_ACCOUNT}", true)]
    public void DirectEdit_LegacyPlaceholderOverUnmaskedCredential_IsRefused(
        string field, string storedValue, bool parentEdit)
    {
        using var stored = JsonDocument.Parse($$"""
        { "channels": { "telegram": { "{{field}}": "{{storedValue}}", "enabled": true } } }
        """);
        var fieldPath = $"channels.telegram.{field}";
        var changes = new Dictionary<string, object?> { [fieldPath] = "***" };

        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            updated, parentEdit ? ["channels.telegram"] : changes.Keys, stored.RootElement);

        Assert.Equal(fieldPath, blocked);
    }

    [Fact]
    public void GatewayRedactionMask_PlaceholderOverMaskedIdOutsideSecretRef_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        { "tools": { "local": { "localService": { "env": { "id": "__OPENCLAW_REDACTED__" } } } } }
        """);
        var changes = new Dictionary<string, object?> { ["tools.local.localService.env.id"] = "***" };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, changes.Keys, stored.RootElement);

        Assert.Equal("tools.local.localService.env.id", blocked);
    }

    // Environment variables named source and id look like a SecretRef but are masked by path.
    [Fact]
    public void GatewayRedactionMask_PlaceholderOverEnvVariablesShapedLikeSecretRef_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        { "tools": { "local": { "localService": { "env": {
          "source": "__OPENCLAW_REDACTED__", "id": "__OPENCLAW_REDACTED__" } } } } }
        """);
        var changes = new Dictionary<string, object?> { ["tools.local.localService.env.id"] = "***" };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, changes.Keys, stored.RootElement);

        Assert.Equal("tools.local.localService.env.id", blocked);
    }

    // A masked entry id cannot find its entry by id, so the guard compares the entry at the same position.
    [Theory]
    [InlineData("secrets")]
    [InlineData("secrets[0].id")]
    public void GatewayRedactionMask_PlaceholderOverMaskedListEntryId_IsRefused(string editedPath)
    {
        using var stored = JsonDocument.Parse("""
        { "secrets": [ { "id": "__OPENCLAW_REDACTED__", "name": "a" } ] }
        """);
        using var editor = JsonDocument.Parse("""
        { "secrets": [ { "id": "***", "name": "a" } ] }
        """);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, [editedPath], stored.RootElement, ["secrets"]);

        Assert.Equal("secrets[0].id", blocked);
    }

    // A masked id puts the list in position order, but a surviving entry with a visible id is still
    // compared with that entry, so removing the first entry cannot hide "***" over the second mask.
    [Fact]
    public void GatewayRedactionMask_PlaceholderAfterRemovalInMaskedIdList_MatchesVisibleId()
    {
        using var stored = JsonDocument.Parse("""
        { "secrets": [
          { "id": "__OPENCLAW_REDACTED__", "value": "${FIRST}" },
          { "id": "${SECOND_ID}", "value": "__OPENCLAW_REDACTED__" } ] }
        """);
        using var list = JsonDocument.Parse("""[ { "id": "${SECOND_ID}", "value": "***" } ]""");
        var changes = new Dictionary<string, object?> { ["secrets"] = list.RootElement.Clone() };

        var plan = ConfigEditorModel.PrepareSave(stored.RootElement, changes, null);
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            plan.Updated, changes.Keys, stored.RootElement, plan.ReplacePaths);

        Assert.Equal(["secrets"], plan.ReplacePaths);
        Assert.Equal("secrets[0].value", blocked);
    }

    // Gateway matches an entry whose id is an env reference by position, so a visible id
    // moved onto the masked entry must not steer the check away from that mask.
    [Fact]
    public void GatewayRedactionMask_PlaceholderOverMaskedEntryWithMovedVisibleId_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        { "secrets": [
          { "slot": 1, "value": "__OPENCLAW_REDACTED__" },
          { "slot": 2, "id": "${SECOND_ID}", "value": "${ALT}" } ] }
        """);
        using var list = JsonDocument.Parse("""
        [ { "slot": 1, "id": "${SECOND_ID}", "value": "***" },
          { "slot": 2, "value": "${ALT}" } ]
        """);
        var changes = new Dictionary<string, object?> { ["secrets"] = list.RootElement.Clone() };

        var plan = ConfigEditorModel.PrepareSave(stored.RootElement, changes, null);
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            plan.Updated, changes.Keys, stored.RootElement, plan.ReplacePaths);

        Assert.Equal("secrets[0].value", blocked);
    }

    // The SecretRef exception reads the loaded object, so a typed id stays editable through a parent
    // edit or a list entry, and adding source to a masked non-SecretRef id does not unlock it.
    [Theory]
    [InlineData("""{ "auth": { "one": { "source": "env", "provider": "default", "id": "__OPENCLAW_REDACTED__" } } }""",
        """{ "auth": { "one": { "source": "env", "provider": "default", "id": "***" } } }""", "auth.one", null)]
    [InlineData("""{ "refs": [ { "id": "one", "ref": { "source": "env", "provider": "default", "id": "__OPENCLAW_REDACTED__" } } ] }""",
        """{ "refs": [ { "id": "one", "ref": { "source": "env", "provider": "default", "id": "***" } } ] }""", "refs[0].ref.id", null)]
    [InlineData("""{ "refs": [ { "name": "one", "ref": { "source": "env", "provider": "default", "id": "__OPENCLAW_REDACTED__" } } ] }""",
        """{ "refs": [ { "name": "one", "ref": { "source": "env", "provider": "default", "id": "***" } } ] }""", "refs[0].ref.id", null)]
    [InlineData("""{ "tools": { "settings": { "id": "__OPENCLAW_REDACTED__" } } }""",
        """{ "tools": { "settings": { "source": "env", "id": "***" } } }""", "tools.settings", "tools.settings.id")]
    public void GatewayRedactionMask_SecretRefIdException_UsesTheLoadedObject(
        string storedJson, string editorJson, string editedPath, string? expected)
    {
        using var stored = JsonDocument.Parse(storedJson);
        using var editor = JsonDocument.Parse(editorJson);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, [editedPath], stored.RootElement);

        Assert.Equal(expected, blocked);
    }

    // A key whose name ends in "[0]" is an object field, not a list entry, so it is not left out.
    [Fact]
    public void BracketedPropertyName_UntouchedPlaceholderInsideList_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        { "groups": [ { "webhookUrls[0]": "***" } ], "enabled": false }
        """);
        var changes = new Dictionary<string, object?> { ["enabled"] = true };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, changes.Keys, stored.RootElement);

        Assert.Equal("groups[0].webhookUrls[0]", blocked);
    }

    // Gateway also masks by path pattern, for example a whole service account object or private_key.
    [Theory]
    [InlineData("channels.googlechat.serviceAccount", "channels.googlechat.serviceAccount")]
    [InlineData("channels.googlechat", "channels.googlechat.serviceAccount")]
    [InlineData("channels.custom.private_key", "channels.custom.private_key")]
    [InlineData("channels.custom", "channels.custom.private_key")]
    public void GatewayRedactionMask_PlaceholderOverMaskOutsideCredentialNames_IsRefused(
        string editedPath, string maskedPath)
    {
        using var stored = JsonDocument.Parse("""
        {
          "channels": {
            "googlechat": { "serviceAccount": "__OPENCLAW_REDACTED__", "enabled": true },
            "custom": { "private_key": "__OPENCLAW_REDACTED__", "enabled": true }
          }
        }
        """);
        var changes = new Dictionary<string, object?> { [maskedPath] = "***" };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, [editedPath], stored.RootElement);

        Assert.Equal(maskedPath, blocked);
    }

    [Theory]
    [InlineData("webhookUrls")]
    [InlineData("apiKeys")]
    public void UntouchedCredentialStringList_UnrelatedEdit_OmitsTheList(string listName)
    {
        using var stored = JsonDocument.Parse($$"""
        { "channels": { "slack": { "{{listName}}": ["***", "<redacted>"], "enabled": false } } }
        """);
        var changes = new Dictionary<string, object?> { ["channels.slack.enabled"] = true };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, changes.Keys, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, changes.Keys, stored.RootElement);

        Assert.Null(blocked);
        var slack = sent.GetProperty("channels").GetProperty("slack");
        Assert.False(slack.TryGetProperty(listName, out _));
        Assert.True(slack.GetProperty("enabled").GetBoolean());
    }

    // Find allows the save only where Remove leaves out the whole list, inside list entries too.
    [Theory]
    [InlineData("""{ "groups": [ { "webhookUrls": ["***"] } ], "enabled": false }""", "")]
    [InlineData("""{ "matrix": { "tokens": [["***"]] }, "enabled": false }""", "matrix")]
    [InlineData("""{ "x": { "items": [ { "id": "a", "tokens": ["***"] } ] }, "enabled": false }""", "x.items")]
    public void UntouchedCredentialStringList_NestedShapes_AreLeftOut(string json, string containerPath)
    {
        using var stored = JsonDocument.Parse(json);
        var changes = new Dictionary<string, object?> { ["enabled"] = true };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, changes.Keys, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(updated, changes.Keys, stored.RootElement);

        Assert.Null(blocked);
        Assert.DoesNotContain("***", sent.GetRawText(), StringComparison.Ordinal);
        Assert.True(sent.GetProperty("enabled").GetBoolean());
        if (containerPath == "x.items")
        {
            // Gateway merges this list by id and keeps the stored tokens for the absent key.
            var entry = sent.GetProperty("x").GetProperty("items")[0];
            Assert.Equal("a", entry.GetProperty("id").GetString());
            Assert.False(entry.TryGetProperty("tokens", out _));
        }
        else if (containerPath == "matrix")
        {
            Assert.False(sent.GetProperty("matrix").TryGetProperty("tokens", out _));
        }
        else
        {
            Assert.False(sent.TryGetProperty("groups", out _));
        }
    }

    [Fact]
    public void EditedCredentialStringList_LegacyPlaceholder_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        { "channels": { "slack": { "webhookUrls": ["***"], "enabled": false } } }
        """);
        using var list = JsonDocument.Parse("""["***", "https://hooks.example/new"]""");
        var changes = new Dictionary<string, object?> { ["channels.slack.webhookUrls"] = list.RootElement.Clone() };
        var updated = ConfigEditorModel.ApplyChanges(stored.RootElement, changes);

        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(updated, changes.Keys, stored.RootElement);

        Assert.Equal("channels.slack.webhookUrls[0]", blocked);
    }

    [Fact]
    public void DottedProviderKey_OmitsUnchangedMaskWithoutSplittingTheKey()
    {
        using var stored = JsonDocument.Parse("""
        { "models": { "providers": { "custom.openai": { "apiKey": "***", "url": "https://old.example" } } } }
        """);
        using var editor = JsonDocument.Parse("""
        { "models": { "providers": { "custom.openai": { "apiKey": "***", "url": "https://new.example" } } } }
        """);
        var edited = new[] { "models.providers" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Null(blocked);
        var provider = sent.GetProperty("models").GetProperty("providers").GetProperty("custom.openai");
        Assert.False(provider.TryGetProperty("apiKey", out _));
        Assert.Equal("https://new.example", provider.GetProperty("url").GetString());
    }

    [Fact]
    public void GatewayRedactionMask_UnrelatedEdit_OmitsApiKeyAndKeepsModels()
    {
        using var stored = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom.openai": {
                "apiKey": "__OPENCLAW_REDACTED__",
                "baseUrl": "https://old.example",
                "models": [ { "id": "m1", "name": "one" } ]
              }
            }
          }
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom.openai": {
                "apiKey": "__OPENCLAW_REDACTED__",
                "baseUrl": "https://new.example",
                "models": [ { "id": "m1", "name": "one" } ]
              }
            }
          }
        }
        """);
        var edited = new[] { "models.providers.custom.openai.baseUrl" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);
        var provider = sent.GetProperty("models").GetProperty("providers").GetProperty("custom.openai");

        Assert.Null(blocked);
        Assert.False(provider.TryGetProperty("apiKey", out _));
        Assert.Equal("https://new.example", provider.GetProperty("baseUrl").GetString());
        Assert.Equal("m1", provider.GetProperty("models")[0].GetProperty("id").GetString());
    }

    [Fact]
    public void GatewayRedactionMask_ParentEdit_RefusesAndKeepsTheDraft()
    {
        using var stored = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom.openai": {
                "apiKey": "__OPENCLAW_REDACTED__",
                "baseUrl": "https://old.example",
                "models": [ { "id": "m1" } ]
              }
            }
          }
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom.openai": {
                "apiKey": "***",
                "baseUrl": "https://draft.example",
                "models": [ { "id": "m1" } ]
              }
            }
          }
        }
        """);
        var edited = new[] { "models.providers" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);
        var provider = sent.GetProperty("models").GetProperty("providers").GetProperty("custom.openai");

        Assert.Equal("models.providers.custom.openai.apiKey", blocked);
        Assert.Equal("***", provider.GetProperty("apiKey").GetString());
        Assert.Equal("https://draft.example", provider.GetProperty("baseUrl").GetString());
    }

    [Fact]
    public void GatewayRedactionMask_DirectEdit_RefusesLegacyPlaceholder()
    {
        using var stored = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom": {
                "apiKey": "__OPENCLAW_REDACTED__",
                "baseUrl": "https://old.example"
              }
            }
          }
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom": {
                "apiKey": "***",
                "baseUrl": "https://old.example"
              }
            }
          }
        }
        """);
        var edited = new[] { "models.providers.custom.apiKey" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);
        var provider = sent.GetProperty("models").GetProperty("providers").GetProperty("custom");

        Assert.Equal("models.providers.custom.apiKey", blocked);
        Assert.Equal("***", provider.GetProperty("apiKey").GetString());
        Assert.Equal("https://old.example", provider.GetProperty("baseUrl").GetString());
    }

    [Fact]
    public void GatewayRedactionMask_DirectSecretRefIdEdit_KeepsTheReplacement()
    {
        using var stored = JsonDocument.Parse("""
        { "auth": { "profiles": { "one": { "source": "env", "provider": "default", "id": "__OPENCLAW_REDACTED__" } } } }
        """);
        using var editor = JsonDocument.Parse("""
        { "auth": { "profiles": { "one": { "source": "env", "provider": "default", "id": "***" } } } }
        """);
        var edited = new[] { "auth.profiles.one.id" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Null(blocked);
        Assert.Equal("***", sent.GetProperty("auth").GetProperty("profiles").GetProperty("one").GetProperty("id").GetString());
    }

    [Fact]
    public void GatewayRedactionMask_EncryptKeyPlaceholder_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        { "channels": { "feishu": { "encryptKey": "__OPENCLAW_REDACTED__" } } }
        """);
        using var editor = JsonDocument.Parse("""
        { "channels": { "feishu": { "encryptKey": "***" } } }
        """);
        var edited = new[] { "channels.feishu.encryptKey" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Equal("channels.feishu.encryptKey", blocked);
        Assert.Equal("***", sent.GetProperty("channels").GetProperty("feishu").GetProperty("encryptKey").GetString());
    }

    [Fact]
    public void GatewayRedactionMask_SecretRefObjectReplacedByPlaceholder_IsRefused()
    {
        using var stored = JsonDocument.Parse("""
        {
          "models": {
            "providers": {
              "custom": {
                "apiKey": { "source": "env", "provider": "default", "id": "__OPENCLAW_REDACTED__" }
              }
            }
          }
        }
        """);
        using var editor = JsonDocument.Parse("""
        { "models": { "providers": { "custom": { "apiKey": "***" } } } }
        """);
        var edited = new[] { "models.providers.custom.apiKey" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);

        Assert.Equal("models.providers.custom.apiKey", blocked);
    }

    [Fact]
    public void GatewayRedactionMask_SecretRefProviderEdit_KeepsTheMaskedId()
    {
        using var stored = JsonDocument.Parse("""
        {
          "auth": {
            "profiles": {
              "one": {
                "source": "env",
                "provider": "one",
                "id": "__OPENCLAW_REDACTED__"
              }
            }
          }
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "auth": {
            "profiles": {
              "one": {
                "source": "env",
                "provider": "two",
                "id": "__OPENCLAW_REDACTED__"
              }
            }
          }
        }
        """);
        var edited = new[] { "auth.profiles" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);
        var profile = sent.GetProperty("auth").GetProperty("profiles").GetProperty("one");

        Assert.Null(blocked);
        Assert.Equal("two", profile.GetProperty("provider").GetString());
        Assert.Equal("__OPENCLAW_REDACTED__", profile.GetProperty("id").GetString());
    }

    [Fact]
    public void DottedProviderKey_NonIdAccountsArray_RefusesAndKeepsTheMask()
    {
        using var stored = JsonDocument.Parse("""
        { "custom.openai": { "accounts": [ { "token": "***", "label": "desk" } ] } }
        """);
        using var editor = JsonDocument.Parse("""
        { "custom.openai": { "accounts": [ { "token": "***", "label": "renamed" } ] } }
        """);
        var edited = new[] { "custom.openai" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Equal("custom.openai.accounts[0].token", blocked);
        var account = sent.GetProperty("custom.openai").GetProperty("accounts")[0];
        Assert.Equal("***", account.GetProperty("token").GetString());
        Assert.Equal("renamed", account.GetProperty("label").GetString());
    }

    [Fact]
    public void DottedProviderKey_UnrelatedEdit_RemovesTheNonIdAccountsArray()
    {
        using var stored = JsonDocument.Parse("""
        { "enabled": false, "custom.openai": { "accounts": [ { "token": "***" } ] } }
        """);
        using var editor = JsonDocument.Parse("""
        { "enabled": true, "custom.openai": { "accounts": [ { "token": "***" } ] } }
        """);
        var edited = new[] { "enabled" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Null(blocked);
        Assert.True(sent.GetProperty("enabled").GetBoolean());
        Assert.False(sent.GetProperty("custom.openai").TryGetProperty("accounts", out _));
    }

    [Fact]
    public void NestedArray_ReorderedOuterIds_DoNotTreatTheOtherRowsArrayAsIdKeyed()
    {
        using var stored = JsonDocument.Parse("""
        {
          "groups": [
            { "id": "row-a", "accounts": [ { "id": "acct-1", "token": "secret-a" } ] },
            { "id": "row-b", "accounts": [ { "token": "***" } ] }
          ]
        }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "groups": [
            { "id": "row-b", "accounts": [ { "token": "***" } ] },
            { "id": "row-a", "accounts": [ { "id": "acct-1", "token": "<redacted>" } ] }
          ]
        }
        """);
        var edited = new[] { "groups" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Equal("groups[0].accounts[0].token", blocked);
        Assert.Equal("***", sent.GetProperty("groups")[0].GetProperty("accounts")[0].GetProperty("token").GetString());
    }

    [Fact]
    public void IdKeyedArray_NewRowWithMask_IsRefusedAndKeepsTheDraft()
    {
        using var stored = JsonDocument.Parse("""
        { "accounts": [ { "id": "acct-1", "token": "<redacted>", "label": "desk" } ] }
        """);
        using var editor = JsonDocument.Parse("""
        {
          "accounts": [
            { "id": "acct-1", "token": "<redacted>", "label": "desk" },
            { "id": "acct-2", "token": "<redacted>", "label": "new" }
          ]
        }
        """);
        var edited = new[] { "accounts" };
        var blocked = ConfigEditorModel.FindUneditedRedactionSentinel(
            editor.RootElement, edited, stored.RootElement);
        var sent = ConfigEditorModel.OmitUntouchedRedactionSentinels(
            editor.RootElement, edited, stored.RootElement);

        Assert.Equal("accounts[1].token", blocked);
        Assert.Equal("<redacted>", sent.GetProperty("accounts")[1].GetProperty("token").GetString());
        Assert.False(sent.GetProperty("accounts")[0].TryGetProperty("token", out _));
    }

    /// <summary>
    /// Models the Gateway config.patch array merge used by these saves:
    /// id-keyed arrays keep omitted keys, other arrays replace, and a
    /// replacement that drops a stored entry is rejected.
    /// </summary>
    private static class GatewayArrayPatch
    {
        public readonly record struct Result(JsonNode Merged, string? Error);

        public static Result Apply(JsonElement stored, JsonElement patch)
        {
            var storedNode = JsonNode.Parse(stored.GetRawText()) ?? new JsonObject();
            var patchNode = JsonNode.Parse(patch.GetRawText()) ?? new JsonObject();
            var merged = MergeObjects(storedNode as JsonObject, patchNode as JsonObject ?? new JsonObject());
            var paths = new List<string>();
            CollectDestructive(storedNode, patchNode, merged, "", paths);
            if (paths.Count == 0)
                return new Result(merged, null);

            return new Result(
                merged,
                "config.patch would remove entries from array path(s): " + string.Join(", ", paths) +
                ". Pass replacePaths with the exact path(s) when this is intentional, or use config.apply for full-config replacement.");
        }

        private static JsonObject MergeObjects(JsonObject? baseObject, JsonObject patch)
        {
            var result = baseObject?.DeepClone().AsObject() ?? new JsonObject();
            foreach (var property in patch)
            {
                if (property.Value is null)
                {
                    result.Remove(property.Key);
                    continue;
                }

                if (result[property.Key] is JsonArray baseArray && property.Value is JsonArray patchArray)
                {
                    result[property.Key] = IsIdKeyed(baseArray)
                        ? MergeIdArray(baseArray, patchArray)
                        : patchArray.DeepClone();
                    continue;
                }

                if (property.Value is JsonObject childPatch)
                {
                    result[property.Key] = MergeObjects(result[property.Key] as JsonObject, childPatch);
                    continue;
                }

                result[property.Key] = property.Value.DeepClone();
            }

            return result;
        }

        private static JsonArray MergeIdArray(JsonArray baseArray, JsonArray patchArray)
        {
            var merged = baseArray.DeepClone().AsArray();
            foreach (var patchEntry in patchArray)
            {
                if (patchEntry is not JsonObject patchObject || !TryGetStringId(patchObject, out var id))
                {
                    merged.Add(patchEntry?.DeepClone());
                    continue;
                }

                var index = IndexOfId(merged, id);
                if (index < 0)
                {
                    merged.Add(patchObject.DeepClone());
                    continue;
                }

                merged[index] = MergeObjects(merged[index] as JsonObject, patchObject);
            }

            return merged;
        }

        private static void CollectDestructive(
            JsonNode? baseNode,
            JsonNode? patch,
            JsonNode? merged,
            string path,
            List<string> paths)
        {
            if (patch is not JsonObject patchObject || baseNode is not JsonObject baseObject)
                return;

            var mergedObject = merged as JsonObject;
            foreach (var property in patchObject)
            {
                var childPath = path.Length == 0 ? property.Key : $"{path}.{property.Key}";
                var baseValue = baseObject[property.Key];
                var mergedValue = mergedObject?[property.Key];
                if (baseValue is JsonArray baseArray)
                {
                    if (property.Value is not JsonArray)
                    {
                        paths.Add(childPath);
                        continue;
                    }

                    if (mergedValue is JsonArray mergedArray)
                    {
                        if (IsIdKeyed(baseArray))
                        {
                            if (!PreservesIds(baseArray, mergedArray))
                            {
                                paths.Add(childPath);
                                continue;
                            }
                        }
                        else if (!PreservesEntries(baseArray, mergedArray))
                        {
                            paths.Add(childPath);
                            continue;
                        }
                    }
                }
                else if (property.Value is JsonObject childPatch)
                {
                    CollectDestructive(baseValue, childPatch, mergedValue, childPath, paths);
                }
            }
        }

        private static bool IsIdKeyed(JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not JsonObject obj || !TryGetStringId(obj, out _))
                    return false;
            }

            return true;
        }

        private static bool PreservesIds(JsonArray baseArray, JsonArray merged)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in merged)
            {
                if (item is JsonObject obj && TryGetStringId(obj, out var id))
                    ids.Add(id);
            }

            foreach (var item in baseArray)
            {
                if (item is not JsonObject obj || !TryGetStringId(obj, out var id) || !ids.Contains(id))
                    return false;
            }

            return true;
        }

        private static bool PreservesEntries(JsonArray baseArray, JsonArray merged)
        {
            var unused = new List<JsonNode?>();
            foreach (var item in merged)
                unused.Add(item);

            foreach (var baseEntry in baseArray)
            {
                var match = unused.FindIndex(item => JsonNode.DeepEquals(item, baseEntry));
                if (match < 0)
                    return false;
                unused.RemoveAt(match);
            }

            return true;
        }

        private static bool TryGetStringId(JsonObject obj, out string id)
        {
            id = "";
            if (obj["id"] is not JsonValue value ||
                !value.TryGetValue<string>(out var text) ||
                string.IsNullOrEmpty(text))
            {
                return false;
            }

            id = text;
            return true;
        }

        private static int IndexOfId(JsonArray array, string id)
        {
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is JsonObject obj &&
                    TryGetStringId(obj, out var existing) &&
                    existing == id)
                {
                    return index;
                }
            }

            return -1;
        }
    }

    [Fact]
    public void DestructiveArrayPaths_ListsOnlyChangedArraysThatLoseEntries()
    {
        using var document = JsonDocument.Parse("""
        {
          "tools": { "allow": ["read", "write"], "deny": ["exec"] },
          "channels": { "slack": { "webhookUrls": ["https://a", "https://b"] } },
          "agents": { "list": ["main"] }
        }
        """);
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "read", "exec" },
            ["tools.deny"] = new object?[] { "exec", "rm" },
            ["channels.slack.webhookUrls"] = new object?[] { "https://b" },
            // The editor's "keep the stored value" marker leaves the array unchanged.
            ["agents.list"] = new object(),
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Equal(
            ["channels.slack.webhookUrls", "tools.allow"],
            ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }

    [Fact]
    public void DestructiveArrayPaths_ListsDeletedArrays()
    {
        using var document = JsonDocument.Parse("""
        {
          "agents": { "list": ["main"] },
          "tools": { "allow": ["read"], "deny": ["exec"] },
          "channels": { "slack": { "webhookUrls": ["https://a"] } }
        }
        """);
        using var tools = JsonDocument.Parse("""{ "deny": ["exec"] }""");
        var changes = new Dictionary<string, object?>
        {
            ["agents.list"] = null,
            ["tools"] = tools.RootElement.Clone(),
            ["channels.slack"] = "off",
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        // tools.allow is omitted from the replacement object, and a merge patch keeps omitted keys.
        Assert.Equal(
            ["agents.list", "channels.slack.webhookUrls"],
            ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }

    [Fact]
    public void DestructiveArrayPaths_ListsIdKeyedArraysOnlyWhenAnIdIsRemoved()
    {
        using var document = JsonDocument.Parse("""
        {
          "agents": { "list": [
            { "id": "main", "name": "Main", "tools": { "allow": ["read", "write"] } },
            { "id": "ops", "name": "Ops", "tools": { "allow": ["exec"] } }
          ] }
        }
        """);
        using var renamed = JsonDocument.Parse("""
        [
          { "id": "main", "name": "Renamed", "tools": { "allow": ["read", "write", "web"] } },
          { "id": "ops", "name": "Ops", "tools": { "allow": ["exec"] } }
        ]
        """);
        using var narrowed = JsonDocument.Parse("""
        [
          { "id": "main", "name": "Main", "tools": { "allow": ["read"] } },
          { "id": "ops", "name": "Ops", "tools": { "allow": ["exec"] } }
        ]
        """);
        using var removed = JsonDocument.Parse("""[ { "id": "main", "name": "Main", "tools": { "allow": ["read", "write"] } } ]""");
        using var duplicated = JsonDocument.Parse("""[ { "id": "main" }, { "id": "main" } ]""");

        string[] PathsFor(JsonElement list)
        {
            var changes = new Dictionary<string, object?> { ["agents.list"] = list.Clone() };
            var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);
            return [.. ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes)];
        }

        Assert.Empty(PathsFor(renamed.RootElement));
        Assert.Equal(["agents.list[].tools.allow"], PathsFor(narrowed.RootElement));
        Assert.Equal(["agents.list"], PathsFor(removed.RootElement));
        // Duplicate ids are left to the Gateway's duplicate-id rejection rather than replaced.
        Assert.Empty(PathsFor(duplicated.RootElement));
    }

    [Fact]
    public void PrepareSave_BlocksSavesThatMoveHiddenValues()
    {
        // Gateway restores every hidden value from the stored value at the same position, replaced or not.
        const string Redacted = "__OPENCLAW_REDACTED__";
        using var document = JsonDocument.Parse($$"""
            {
              "slack": { "webhookUrls": ["{{Redacted}}", "{{Redacted}}"], "keys": ["{{Redacted}}", "a", "b"] },
              "agents": { "list": [{ "id": "a", "token": "{{Redacted}}" }, { "id": "b", "token": "{{Redacted}}" }] }
            }
            """);

        ConfigSavePlan Save(string path, object? value) =>
            ConfigEditorModel.PrepareSave(document.RootElement, new Dictionary<string, object?> { [path] = value }, null);
        void AssertBlocked(string path, object? value)
        {
            Assert.Equal([path], Save(path, value).ShiftedRedactions);
        }
        void AssertAllowed(string path, object? value, bool replaces)
        {
            var plan = Save(path, value);
            Assert.Equal(replaces ? [path] : [], plan.ReplacePaths);
            Assert.Empty(plan.ShiftedRedactions);
        }
        Dictionary<string, object?> Agent(string id, string token) => new() { ["id"] = id, ["token"] = token };

        AssertBlocked("slack.webhookUrls", new[] { Redacted, "https://retyped", Redacted });
        AssertBlocked("slack.keys", new[] { "a", Redacted });
        // Inserts and reorders keep every entry, so they need no replacePaths, but still move hidden values.
        AssertBlocked("slack.keys", new[] { "new", Redacted, "a", "b" });
        Assert.Empty(Save("slack.keys", new[] { "new", Redacted, "a", "b" }).ReplacePaths);
        AssertBlocked("slack.keys", new[] { "a", "b", Redacted });
        // Identical hidden values cannot say which one was removed; Gateway would keep the first ones.
        AssertBlocked("slack.webhookUrls", new[] { Redacted });
        AssertBlocked("slack.webhookUrls", new[] { Redacted, "https://new" });
        AssertBlocked("slack.webhookUrls", new[] { "https://retyped", Redacted });
        // Hidden values that stay at their index are restored correctly.
        AssertAllowed("slack.webhookUrls", Array.Empty<string>(), replaces: true);
        AssertAllowed("slack.webhookUrls", new[] { Redacted, Redacted, "https://new" }, replaces: false);
        AssertAllowed("slack.webhookUrls", new[] { "https://one", "https://two" }, replaces: true);
        AssertAllowed("slack.keys", new[] { Redacted, "a" }, replaces: true);
        AssertAllowed("slack.keys", new[] { Redacted, "x", "b" }, replaces: true);

        // Restoring is positional for id-keyed entries too, so a moved or reordered entry is unsafe.
        AssertBlocked("agents.list", new[] { Agent("b", Redacted) });
        AssertBlocked("agents.list", new[] { Agent("b", Redacted), Agent("a", Redacted) });
        AssertAllowed("agents.list", new[] { Agent("a", Redacted) }, replaces: true);
        AssertAllowed("agents.list", new[] { Agent("b", "retyped") }, replaces: true);
        AssertAllowed("agents.list", new[] { Agent("a", Redacted), Agent("b", Redacted), Agent("c", "new") }, replaces: false);
        Assert.True(Save("agents.list", new[] { Agent("a", Redacted) }).RemovesId);
        Assert.False(Save("slack.keys", new[] { Redacted, "a" }).RemovesId);

        // JSON-edited lists of objects without ids follow the same positional rule.
        using var hooks = JsonDocument.Parse($$"""
            { "hooks": [{ "name": "a", "url": "{{Redacted}}" }, { "name": "b", "url": "{{Redacted}}" }] }
            """);
        var hookPlan = ConfigEditorModel.PrepareSave(hooks.RootElement, new Dictionary<string, object?>
        {
            ["hooks"] = new[] { new Dictionary<string, object?> { ["name"] = "b", ["url"] = Redacted } },
        }, null);
        Assert.Equal(["hooks"], hookPlan.ShiftedRedactions);

        // A hidden id is not an identity: Gateway would restore the first entry's id onto the second.
        using var hiddenIdDocument = JsonDocument.Parse($$"""
            { "agents": { "list": [{ "id": "{{Redacted}}", "token": "a" }, { "id": "{{Redacted}}", "token": "b" }] } }
            """);
        var hiddenIdPlan = ConfigEditorModel.PrepareSave(hiddenIdDocument.RootElement, new Dictionary<string, object?>
        {
            ["agents.list"] = new[] { new Dictionary<string, object?> { ["id"] = Redacted, ["token"] = "b" } },
        }, null);
        Assert.Equal(["agents.list"], hiddenIdPlan.ShiftedRedactions);
        // Hidden ids may still be ids to an older Gateway, so the plain retry is disabled.
        Assert.True(hiddenIdPlan.RemovesId);
    }

    [Fact]
    public void PrepareSave_ChecksHiddenValuesInSiblingsOfAReplacedNestedList()
    {
        // Removing from one agent's tools sends agents.list[].urls, which Gateway applies to every agent.
        const string Redacted = "__OPENCLAW_REDACTED__";
        using var document = JsonDocument.Parse($$"""
            { "agents": { "list": [
              { "id": "a", "urls": ["{{Redacted}}", "https://plain"] },
              { "id": "b", "urls": ["https://x", "https://y"] }
            ] } }
            """);
        using var edited = JsonDocument.Parse($$"""
            [
              { "id": "a", "urls": ["https://plain", "{{Redacted}}"] },
              { "id": "b", "urls": ["https://x"] }
            ]
            """);

        var plan = ConfigEditorModel.PrepareSave(document.RootElement,
            new Dictionary<string, object?> { ["agents.list"] = edited.RootElement.Clone() }, null);

        Assert.Equal(["agents.list[].urls"], plan.ReplacePaths);
        Assert.Equal(["agents.list[].urls"], plan.ShiftedRedactions);
    }

    [Fact]
    public void PrepareSave_BlocksANestedReplaceThatWouldAlsoReplaceASiblingsMergedList()
    {
        // agents.list[].tools in replacePaths replaces tools in every agent, not just the one that lost an id.
        using var document = JsonDocument.Parse("""
            { "agents": { "list": [
              { "id": "a", "tools": [{ "id": "x" }, { "id": "y" }] },
              { "id": "b", "tools": [{ "id": "z", "mode": "read" }] }
            ] } }
            """);
        ConfigSavePlan Save(string json)
        {
            using var value = JsonDocument.Parse(json);
            return ConfigEditorModel.PrepareSave(document.RootElement,
                new Dictionary<string, object?> { ["agents.list"] = value.RootElement.Clone() }, null);
        }

        var mixed = Save("""
            [{ "id": "a", "tools": [{ "id": "x" }] }, { "id": "b", "tools": [{ "id": "z", "mode": "write" }] }]
            """);
        Assert.Equal(["agents.list[].tools"], mixed.MixedListEdits);
        var duplicateSibling = Save("""
            [{ "id": "a", "tools": [{ "id": "x" }] }, { "id": "b", "tools": [{ "id": "z" }, { "id": "z" }] }]
            """);
        Assert.Equal(["agents.list[].tools"], duplicateSibling.MixedListEdits);

        var removalOnly = Save("""
            [{ "id": "a", "tools": [{ "id": "x" }] }, { "id": "b", "tools": [{ "id": "z", "mode": "read" }] }]
            """);
        Assert.Empty(removalOnly.MixedListEdits);
        Assert.Equal(["agents.list[].tools"], removalOnly.ReplacePaths);
        Assert.Empty(Save("""
            [{ "id": "a", "tools": [{ "id": "x" }, { "id": "y" }] }, { "id": "b", "tools": [{ "id": "z", "mode": "write" }] }]
            """).MixedListEdits);
    }

    [Fact]
    public void PrepareSave_BlocksReplacingAListWhoseRemainingEntriesHaveDuplicateChildIds()
    {
        // Removing agent "b" replaces agents.list, and a replace skips the duplicate-id check for tools inside "a".
        using var document = JsonDocument.Parse("""
            { "agents": { "list": [
              { "id": "a", "tools": [{ "id": "x" }] },
              { "id": "b" }
            ] } }
            """);
        ConfigSavePlan Save(string json)
        {
            using var value = JsonDocument.Parse(json);
            return ConfigEditorModel.PrepareSave(document.RootElement,
                new Dictionary<string, object?> { ["agents.list"] = value.RootElement.Clone() }, null);
        }

        var duplicateChild = Save("""[{ "id": "a", "tools": [{ "id": "x" }, { "id": "x" }] }]""");
        Assert.Equal(["agents.list"], duplicateChild.DuplicateIdReplaces);
        var unique = Save("""[{ "id": "a", "tools": [{ "id": "x" }, { "id": "y" }] }]""");
        Assert.Empty(unique.DuplicateIdReplaces);
        Assert.Equal(["agents.list"], unique.ReplacePaths);
    }

    [Fact]
    public void PrepareSave_ClearingAListWithHiddenIdsDisablesThePlainRetry()
    {
        // An older Gateway merges this list by its (hidden) ids and would keep every entry.
        using var document = JsonDocument.Parse("""
            { "hooks": [{ "id": "__OPENCLAW_REDACTED__", "url": "a" }, { "id": "__OPENCLAW_REDACTED__", "url": "b" }] }
            """);

        var plan = ConfigEditorModel.PrepareSave(document.RootElement,
            new Dictionary<string, object?> { ["hooks"] = Array.Empty<object?>() }, null);

        Assert.Equal(["hooks"], plan.ReplacePaths);
        Assert.True(plan.RemovesId);
    }

    [Fact]
    public void PrepareSave_BlocksDroppingSomeIdenticalHiddenEntriesInNestedAndIdKeyedLists()
    {
        // Identical hidden entries are restored by position, so keeping only some of them keeps the wrong ones.
        const string Redacted = "__OPENCLAW_REDACTED__";
        using var document = JsonDocument.Parse($$"""
            {
              "channels": { "slack": { "accounts": { "main": { "webhookUrls": ["{{Redacted}}", "{{Redacted}}", "https://plain"] } } } },
              "agents": { "list": [{ "id": "a", "urls": ["{{Redacted}}", "{{Redacted}}"] }, { "id": "b", "urls": [] }] },
              "hooks": [{ "url": "{{Redacted}}" }, { "url": "{{Redacted}}" }]
            }
            """);
        ConfigSavePlan Save(string path, string json)
        {
            using var value = JsonDocument.Parse(json);
            return ConfigEditorModel.PrepareSave(document.RootElement,
                new Dictionary<string, object?> { [path] = value.RootElement.Clone() }, null);
        }

        const string Urls = "channels.slack.accounts.main.webhookUrls";
        Assert.Equal([Urls], Save(Urls, $$"""["{{Redacted}}", "https://plain"]""").ShiftedRedactions);
        var dropAll = Save(Urls, """["https://plain"]""");
        Assert.Empty(dropAll.ShiftedRedactions);
        Assert.Equal([Urls], dropAll.ReplacePaths);
        Assert.Empty(Save(Urls, $$"""["{{Redacted}}", "{{Redacted}}"]""").ShiftedRedactions);

        Assert.Equal(["agents.list[].urls"],
            Save("agents.list", $$"""[{ "id": "a", "urls": ["{{Redacted}}"] }, { "id": "b", "urls": [] }]""").ShiftedRedactions);
        var emptied = Save("agents.list", """[{ "id": "a", "urls": [] }, { "id": "b", "urls": [] }]""");
        Assert.Empty(emptied.ShiftedRedactions);
        Assert.Equal(["agents.list[].urls"], emptied.ReplacePaths);
        // Distinct id-keyed entries are not duplicates, so removing a whole entry is still allowed.
        var removedB = Save("agents.list", $$"""[{ "id": "a", "urls": ["{{Redacted}}", "{{Redacted}}"] }]""");
        Assert.Empty(removedB.ShiftedRedactions);
        Assert.Equal(["agents.list"], removedB.ReplacePaths);

        Assert.Equal(["hooks"], Save("hooks", $$"""[{ "url": "{{Redacted}}" }]""").ShiftedRedactions);
        Assert.Empty(Save("hooks", "[]").ShiftedRedactions);
    }

    [Fact]
    public void PrepareSave_MarksIdRemovalsEvenWhenTheDraftHasDuplicateIds()
    {
        using var document = JsonDocument.Parse("""{ "agents": { "list": [{ "id": "a" }, { "id": "b" }] } }""");
        using var duplicated = JsonDocument.Parse("""[{ "id": "a" }, { "id": "a" }]""");

        var plan = ConfigEditorModel.PrepareSave(document.RootElement,
            new Dictionary<string, object?> { ["agents.list"] = duplicated.RootElement.Clone() }, null);

        // The duplicate is left to the Gateway's rejection, but older Gateways must not report success.
        Assert.Empty(plan.ReplacePaths);
        Assert.True(plan.RemovesId);
    }
    [Fact]
    public void PrepareSave_TreatsHiddenListsAsChangedWhenTheSaveIsStale()
    {
        // Another writer may have rotated a hidden value; both snapshots still show the placeholder.
        const string Redacted = "__OPENCLAW_REDACTED__";
        using var snapshot = JsonDocument.Parse($$"""{ "slack": { "webhookUrls": ["{{Redacted}}", "https://plain"] } }""");
        var changes = new Dictionary<string, object?> { ["slack.webhookUrls"] = new[] { Redacted } };

        var stale = ConfigEditorModel.PrepareSave(snapshot.RootElement, changes, Origins(changes, snapshot.RootElement));
        Assert.Equal(["slack.webhookUrls"], stale.ReplacePaths);
        Assert.Equal(["slack.webhookUrls"], stale.Conflicts);
        Assert.Empty(ConfigEditorModel.PrepareSave(snapshot.RootElement, changes, null).Conflicts);
    }

    [Fact]
    public void PrepareSave_ReportsRemovalsFromArraysAnotherWriterChanged()
    {
        using var editBase = JsonDocument.Parse(
            """{ "tools": { "allow": ["read", "write"], "deny": ["exec"] }, "agents": { "list": [{ "id": "a" }, { "id": "b" }] } }""");
        // Another writer appended to tools.allow and added agent c before this stale save was retried.
        using var current = JsonDocument.Parse(
            """{ "tools": { "allow": ["read", "write", "web"], "deny": ["exec"] }, "agents": { "list": [{ "id": "a" }, { "id": "b" }, { "id": "c" }] } }""");
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "read" },
            ["tools.deny"] = new object?[] { "rm" },
            ["agents.list"] = new object?[] { new Dictionary<string, object?> { ["id"] = "a" } },
        };

        var plan = ConfigEditorModel.PrepareSave(current.RootElement, changes, Origins(changes, editBase.RootElement));
        var (replacePaths, conflicts) = (plan.ReplacePaths, plan.Conflicts);

        Assert.Equal(["agents.list", "tools.allow", "tools.deny"], replacePaths);
        Assert.Equal(["agents.list", "tools.allow"], conflicts);
        Assert.Empty(ConfigEditorModel.PrepareSave(current.RootElement, changes, null).Conflicts);

        // Another writer emptied a list the user had narrowed: nothing is removed from the refreshed
        // config, but saving would resurrect the user's remaining entries.
        using var emptied = JsonDocument.Parse("""{ "tools": { "allow": [], "deny": ["exec"] } }""");
        var narrowed = new Dictionary<string, object?> { ["tools.allow"] = new object?[] { "read" } };
        var emptiedSave = ConfigEditorModel.PrepareSave(emptied.RootElement, narrowed, Origins(narrowed, editBase.RootElement));
        Assert.Empty(emptiedSave.ReplacePaths);
        Assert.Equal(["tools.allow"], emptiedSave.Conflicts);

        // Only drafts whose origin differs from the save base are checked.
        var toolsOnly = new Dictionary<string, JsonElement> { ["tools.allow"] = editBase.RootElement };
        Assert.Equal(["tools.allow"], ConfigEditorModel.PrepareSave(current.RootElement, changes, toolsOnly).Conflicts);
    }

    [Fact]
    public void PrepareSave_TreatsARemovalPathThatCannotBeResolvedAsChanged()
    {
        // A dotted key cannot be addressed by a dotted path, so the comparison must not pass by default.
        using var editBase = JsonDocument.Parse("""{ "a": { "vendor": { "vendor.urls": ["x", "y"] } } }""");
        using var current = JsonDocument.Parse("""{ "a": { "vendor": { "vendor.urls": ["x", "z"] } } }""");
        var changes = new Dictionary<string, object?>
        {
            ["a.vendor"] = new Dictionary<string, object?> { ["vendor.urls"] = new object?[] { "x" } },
        };

        Assert.Equal(["a.vendor.vendor.urls"], ConfigEditorModel.PrepareSave(
            current.RootElement, changes, Origins(changes, editBase.RootElement)).Conflicts);
    }

    [Theory]
    // Clearing a dotted-key list another writer appended to is a conflict, found by the removal check alone.
    [InlineData("""{ "a": { "vendor.urls": ["x", "y"] } }""", """{ "a": { "vendor.urls": ["x", "y", "z"] } }""", "a.vendor.urls", null)]
    // Nobody else changed it, so the removal saves.
    [InlineData("""{ "a": { "vendor.urls": ["x", "y"] } }""", """{ "a": { "vendor.urls": ["x", "y"] } }""", null, null)]
    // A literal "vendor.urls" key beside a nested vendor.urls list: Gateway could replace either, so Save is refused.
    [InlineData("""{ "a": { "vendor.urls": ["x", "y"], "vendor": { "urls": ["p"] } } }""",
        """{ "a": { "vendor.urls": ["x", "y"], "vendor": { "urls": ["p"] } } }""", null, "a.vendor.urls")]
    // The same twin with a concurrent add to the literal list is also a conflict.
    [InlineData("""{ "a": { "vendor.urls": ["x", "y"], "vendor": { "urls": ["p"] } } }""",
        """{ "a": { "vendor.urls": ["x", "y", "z"], "vendor": { "urls": ["p"] } } }""", "a.vendor.urls", "a.vendor.urls")]
    public void PrepareSave_ChecksAClearedDottedKeyListByItsKeySegments(
        string origin, string current, string? conflict, string? ambiguous)
    {
        using var editBase = JsonDocument.Parse(origin);
        using var now = JsonDocument.Parse(current);
        var changes = new Dictionary<string, object?> { ["a"] = new Dictionary<string, object?> { ["vendor.urls"] = null } };

        var plan = ConfigEditorModel.PrepareSave(now.RootElement, changes, Origins(changes, editBase.RootElement));

        Assert.Equal(conflict is null ? [] : [conflict], plan.Conflicts);
        Assert.Equal(ambiguous is null ? [] : [ambiguous], plan.AmbiguousReplacePaths);
        Assert.Equal(["a.vendor.urls"], plan.ReplacePaths);
    }

    [Theory]
    // Removing the nested vendor.urls beside a literal "vendor.urls" list: the replace path names both.
    [InlineData("""{ "a": { "vendor.urls": ["x"], "vendor": { "urls": ["p", "q"] } } }""", "a.vendor", """{ "urls": ["p"] }""", "a.vendor.urls", true)]
    // Dots split differently still give the same replace path.
    [InlineData("""{ "a.b": { "c": ["x", "y"] }, "a": { "b.c": ["z"] } }""", "a", """{ "b.c": [] }""", "a.b.c", true)]
    // A scalar twin is never replaced as a list, so the removal saves.
    [InlineData("""{ "a": { "vendor.urls": "s", "vendor": { "urls": ["p", "q"] } } }""", "a.vendor", """{ "urls": ["p"] }""", "a.vendor.urls", false)]
    // An empty key segment is kept, so "vendor..urls" does not collide with vendor.urls.
    [InlineData("""{ "a": { "vendor..urls": ["x", "y"], "vendor": { "urls": ["p"] } } }""", "a", """{ "vendor..urls": ["x"], "vendor": { "urls": ["p"] } }""", "a.vendor..urls", false)]
    // Inside id-keyed entries the list[] path is checked the same way.
    [InlineData("""{ "l": [{ "id": "x", "v.u": ["a", "b"], "v": { "u": ["c"] } }] }""", "l", """[{ "id": "x", "v.u": ["a"], "v": { "u": ["c"] } }]""", "l[].v.u", true)]
    // Gateway normalizes a replace path before matching ("[n]." becomes "[].", a trailing "[]" is stripped,
    // whitespace is trimmed), so a key that normalization could change is refused.
    [InlineData("""{ "a": { "v[0]": ["x", "y"] } }""", "a", """{ "v[0]": ["x"] }""", "a.v[0]", true)]
    [InlineData("""{ "a": { "v[]": ["x", "y"] } }""", "a", """{ "v[]": ["x"] }""", "a.v[]", true)]
    [InlineData("""{ "a": { "v ": ["x", "y"] } }""", "a", """{ "v ": ["x"] }""", "a.v ", true)]
    // JavaScript's trim() strips a byte order mark too.
    [InlineData("{ \"a\": { \"v\uFEFF\": [\"x\", \"y\"] } }", "a", "{ \"v\uFEFF\": [\"x\"] }", "a.v\uFEFF", true)]
    // An ideographic space is whitespace to both JavaScript's trim() and .NET.
    [InlineData("{ \"a\": { \"v\u3000\": [\"x\", \"y\"] } }", "a", "{ \"v\u3000\": [\"x\"] }", "a.v\u3000", true)]
    // A bracket key above the list, and inside id-keyed entries where Gateway rewrites "[n]." to "[].".
    [InlineData("""{ "a": { "v[0]": { "u": ["x", "y"] } } }""", "a", """{ "v[0]": { "u": ["x"] } }""", "a.v[0].u", true)]
    [InlineData("""{ "l": [{ "id": "x", "v[0]": { "urls": ["a", "b"] } }] }""", "l", """[{ "id": "x", "v[0]": { "urls": ["a"] } }]""", "l[].v[0].urls", true)]
    public void PrepareSave_RefusesAReplacePathThatNamesTwoArrays(
        string config, string path, string draft, string replacePath, bool ambiguous)
    {
        using var root = JsonDocument.Parse(config);
        using var value = JsonDocument.Parse(draft);
        var changes = new Dictionary<string, object?> { [path] = value.RootElement.Clone() };

        var plan = ConfigEditorModel.PrepareSave(root.RootElement, changes, null);

        Assert.Equal([replacePath], plan.ReplacePaths);
        Assert.Equal(ambiguous ? [replacePath] : [], plan.AmbiguousReplacePaths);
    }

    [Fact]
    public void PrepareSave_ReportsAnAppendToAListAnotherWriterChanged()
    {
        using var editBase = JsonDocument.Parse("""{ "tools": { "allow": ["a", "b"], "deny": ["x"] } }""");
        // Another writer removed b and nothing else before the stale save was retried.
        using var current = JsonDocument.Parse("""{ "tools": { "allow": ["a"], "deny": ["x"] } }""");
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "a", "b", "c" },
            ["tools.deny"] = new object?[] { "x", "y" },
            ["tools.extra"] = new object?[] { "z" },
        };

        var plan = ConfigEditorModel.PrepareSave(current.RootElement, changes, Origins(changes, editBase.RootElement));

        // Sending [a, b, c] would bring b back; the untouched and new lists still save.
        Assert.Equal(["tools.allow"], plan.Conflicts);
        Assert.Empty(ConfigEditorModel.PrepareSave(current.RootElement, changes, null).Conflicts);
    }

    [Theory]
    // A parent-object draft carries an untouched list another writer narrowed.
    [InlineData("""{ "a": { "policy": { "n": 1, "allow": ["a", "b"] } } }""", """{ "a": { "policy": { "n": 1, "allow": ["a"] } } }""",
        "a.policy", """{ "n": 2, "allow": ["a", "b"] }""", "a.policy.allow")]
    // An id-keyed draft that only edits a scalar still sends each entry's lists.
    [InlineData("""{ "agents": { "list": [{ "id": "x", "n": 1, "tools": { "allow": ["a", "b"] } }] } }""",
        """{ "agents": { "list": [{ "id": "x", "n": 1, "tools": { "allow": ["a"] } }] } }""",
        "agents.list", """[{ "id": "x", "n": 2, "tools": { "allow": ["a", "b"] } }]""", "agents.list[].tools.allow")]
    // Another entry of the same id-keyed list changed: the whole list is compared, so this over-blocks.
    [InlineData("""{ "agents": { "list": [{ "id": "x", "n": 1, "tools": { "allow": ["a"] } }, { "id": "y", "n": 1 }] } }""",
        """{ "agents": { "list": [{ "id": "x", "n": 1, "tools": { "allow": ["a"] } }, { "id": "y", "n": 5 }] } }""",
        "agents.list", """[{ "id": "x", "n": 2, "tools": { "allow": ["a"] } }, { "id": "y", "n": 1 }]""",
        "agents.list[].tools.allow")]
    // An id-keyed draft with no nested list is merged by id, so a concurrent edit is not a conflict.
    [InlineData("""{ "agents": { "list": [{ "id": "x", "n": 1 }] } }""", """{ "agents": { "list": [{ "id": "x", "n": 1, "m": 3 }] } }""",
        "agents.list", """[{ "id": "x", "n": 2 }]""", null)]
    // A dotted key nobody else changed takes an append after an unrelated push.
    [InlineData("""{ "a": { "gpt-4.1": ["x"] }, "m": 1 }""", """{ "a": { "gpt-4.1": ["x"] }, "m": 2 }""",
        "a", """{ "gpt-4.1": ["x", "y"] }""", null)]
    // A dotted key another writer changed is a conflict.
    [InlineData("""{ "a": { "vendor.urls": ["x", "y"] } }""", """{ "a": { "vendor.urls": ["x"] } }""",
        "a", """{ "vendor.urls": ["x", "y", "z"] }""", "a.vendor.urls")]
    // A literal "vendor.urls" key is compared apart from a nested vendor.urls list with the same display path.
    [InlineData("""{ "a": { "vendor.urls": ["x", "y"], "vendor": { "urls": ["p"] } } }""",
        """{ "a": { "vendor.urls": ["x"], "vendor": { "urls": ["p"] } } }""",
        "a", """{ "vendor.urls": ["x", "y"], "vendor": { "urls": ["p", "q"] } }""", "a.vendor.urls")]
    // Behind an id-keyed list, a dotted key is covered by comparing the whole outer list.
    [InlineData("""{ "agents": { "list": [{ "id": "x", "n": 1, "v": { "w.urls": ["a", "b"] } }] } }""",
        """{ "agents": { "list": [{ "id": "x", "n": 1, "v": { "w.urls": ["a"] } }] } }""",
        "agents.list", """[{ "id": "x", "n": 2, "v": { "w.urls": ["a", "b"] } }]""", "agents.list[].v.w.urls")]
    // A hidden list nobody else changed still takes an append after an unrelated push.
    [InlineData("""{ "s": { "urls": ["__OPENCLAW_REDACTED__"] }, "m": 1 }""", """{ "s": { "urls": ["__OPENCLAW_REDACTED__"] }, "m": 2 }""",
        "s.urls", """["__OPENCLAW_REDACTED__", "https://new"]""", null)]
    public void PrepareSave_ReportsListsInADraftThatAnotherWriterChanged(
        string origin, string current, string path, string draft, string? conflict)
    {
        using var editBase = JsonDocument.Parse(origin);
        using var now = JsonDocument.Parse(current);
        using var value = JsonDocument.Parse(draft);
        var changes = new Dictionary<string, object?> { [path] = value.RootElement.Clone() };

        var plan = ConfigEditorModel.PrepareSave(now.RootElement, changes, Origins(changes, editBase.RootElement));

        Assert.Equal(conflict is null ? [] : [conflict], plan.Conflicts);
    }

    private static Dictionary<string, JsonElement> Origins(IReadOnlyDictionary<string, object?> changes, JsonElement origin) =>
        changes.Keys.ToDictionary(path => path, _ => origin);

    [Fact]
    public void ConfigPageRefusesConflictingOrShiftedSavesAndRequiresReplacePathsForIdRemovals()
    {
        // Tray.Tests cannot drive ConfigPage saves; the mounted UI tests cover the conflict flows.
        var source = File.ReadAllText(Path.Combine(
            TestRepositoryPaths.GetRepositoryRoot(), "src", "OpenClaw.Tray.WinUI", "Pages", "ConfigPage.xaml.cs"));
        Assert.Contains("if (plan.Conflicts.Count > 0)", source);
        Assert.Contains("if (plan.ShiftedRedactions.Count > 0)", source);
        Assert.Contains("requireReplacePaths: plan.RemovesId", source);
    }

    [Fact]
    public void DestructiveArrayPaths_IsEmptyForAppendsReordersAndNewArrays()
    {
        using var document = JsonDocument.Parse("""{ "tools": { "allow": ["read", "write"] } }""");
        var changes = new Dictionary<string, object?>
        {
            ["tools.allow"] = new object?[] { "write", "read", "exec" },
            ["tools.deny"] = new object?[] { "exec" },
        };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Empty(ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }

    [Fact]
    public void DestructiveArrayPaths_ListsNestedArraysReplacedThroughAnObjectChange()
    {
        using var document = JsonDocument.Parse("""{ "tools": { "allow": ["read", "write"], "mode": "on" } }""");
        using var tools = JsonDocument.Parse("""{ "allow": ["read"], "mode": "off" }""");
        var changes = new Dictionary<string, object?> { ["tools"] = tools.RootElement.Clone() };

        var updated = ConfigEditorModel.ApplyChanges(document.RootElement, changes);

        Assert.Equal(["tools.allow"], ConfigEditorModel.DestructiveArrayPaths(document.RootElement, updated, changes));
    }
}
