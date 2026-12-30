from __future__ import annotations

import json
import logging
import urllib.error
from unittest.mock import MagicMock, patch

import pytest

from farmbot.batch_digest import (
    DISCORD_CONTENT_LIMIT,
    WEBHOOK_TIMEOUT,
    format_batch_digest,
    send_discord_webhook,
)

VALID_TOKEN = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_token"
VALID_WEBHOOK = f"https://discord.com/api/webhooks/123456789012345678/{VALID_TOKEN}"


class TestFormatBatchDigest:
    def test_full_summary_contains_all_fields(self) -> None:
        summary = {
            "account_label": "Main Village",
            "stars": 14,
            "attacks": 5,
            "avg_dmg": 88.45,
            "gold_delta": 1_950_000,
            "elixir_delta": -120_000,
            "dark_delta": 18_500,
            "upgraded_heroes": [{"name": "Archer Queen", "level": 80}],
            "upgraded_buildings": ["Eagle Artillery (Lv 6)", "Scattershot (Lv 4)"],
            "expiring_snacks": [{"name": "Builder Bite", "expires_in": "2h"}],
            "free_bundles_waiting": ["Daily Trader Potion", "Clan Event Pack"],
            "snow_on": True,
        }
        digest = format_batch_digest(summary)
        assert "Main Village" in digest
        assert "Stars: 14 (5 attacks)" in digest
        assert "Avg Dmg: 88.5%" in digest
        assert "G +1.95M" in digest
        assert "E -120k" in digest
        assert "D +18.5k" in digest
        assert "Upgraded Heroes: Archer Queen (Lv 80)" in digest
        assert "Upgraded Buildings: Eagle Artillery (Lv 6), Scattershot (Lv 4)" in digest
        assert "Expiring Snacks: Builder Bite (2h)" in digest
        assert "Free Bundles Waiting: Daily Trader Potion, Clan Event Pack" in digest
        assert "Snow: ON" in digest

    def test_nested_deltas_and_upgrades_supported(self) -> None:
        summary = {
            "account": "Alt-2",
            "total_stars": 6,
            "avg_damage": 72,
            "loot_delta": {"gold": 500_000, "elixir": 250_000, "dark_elixir": 4_200},
            "upgrades": {"heroes": ["Royal Champion"], "buildings": ["Air Defense"]},
            "free_bundles": 2,
            "snow": False,
        }
        digest = format_batch_digest(summary)
        assert "Alt-2" in digest
        assert "Stars: 6" in digest
        assert "Avg Dmg: 72.0%" in digest
        assert "G +500k | E +250k | D +4.2k" in digest
        assert "Upgraded Heroes: Royal Champion" in digest
        assert "Upgraded Buildings: Air Defense" in digest
        assert "Free Bundles Waiting: 2" in digest
        assert "Snow: ON" not in digest

    def test_empty_and_partial_dicts_are_safe(self) -> None:
        assert format_batch_digest({}) == "Batch Digest — Account"
        partial = {"gold_delta": 0, "upgraded_heroes": [], "expiring_snacks": None, "snow_on": False}
        digest = format_batch_digest(partial)
        assert "Batch Digest — Account" in digest
        assert "G +0" in digest
        assert "Upgraded Heroes" not in digest
        assert "Expiring Snacks" not in digest
        assert "Snow: ON" not in digest
        assert "None" not in digest

    def test_scrubs_tokens_webhooks_and_player_tags(self) -> None:
        raw_tg_token = "123456789:ABCdefGHIjklMNOpqrSTUvwxYZ1234567"
        raw_tag = "#2PP9LQGR"
        summary = {
            "account_label": f"Main {raw_tag} Wall #12",
            "player_tag": raw_tag,
            "telegram_token": raw_tg_token,
            "webhook_url": VALID_WEBHOOK,
            "free_bundles_waiting": [
                f"Check {VALID_WEBHOOK}",
                f"token={raw_tg_token}",
                "Bearer super_secret_bearer_token_99",
            ],
            "expiring_snacks": [f"Snack for {raw_tag}"],
        }
        digest = format_batch_digest(summary)
        assert raw_tg_token not in digest
        assert VALID_TOKEN not in digest
        assert VALID_WEBHOOK not in digest
        assert raw_tag not in digest
        assert "2PP9LQGR" not in digest
        assert "super_secret_bearer_token_99" not in digest
        # Plain numeric counter should stay readable.
        assert "Wall #12" in digest


class TestSendDiscordWebhook:
    @pytest.mark.parametrize(
        "bad_url",
        [
            "",
            "   ",
            "http://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx",
            "https://evil.example.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx",
            "https://discord.com.evil.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx",
            "https://user:pass@discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx",
            "https://discord.com:8443/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx",
            "https://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx?wait=true",
            "https://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx#frag",
            "https://discord.com/api/webhooks/notanumber/AbCdEfGhIjKlMnOpQrStUvWx",
            "https://discord.com/other/path/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWx",
        ],
    )
    def test_rejects_disallowed_urls_without_network_call(self, bad_url: str, caplog: pytest.LogCaptureFixture) -> None:
        with (
            patch("farmbot.batch_digest.urllib.request.build_opener") as mock_build,
            caplog.at_level(logging.WARNING, logger="farmbot.batch_digest"),
        ):
            assert send_discord_webhook(bad_url, "hello") is False
            mock_build.assert_not_called()
        assert "AbCdEfGhIjKlMnOpQrStUvWx" not in caplog.text

    @pytest.mark.parametrize(
        "host",
        ["discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com"],
    )
    def test_allows_official_discord_hosts_and_sends_with_timeout(self, host: str) -> None:
        url = f"https://{host}/api/webhooks/123456789012345678/{VALID_TOKEN}"
        fake_response = MagicMock()
        fake_response.status = 204
        fake_response.__enter__.return_value = fake_response
        fake_response.__exit__.return_value = False
        fake_opener = MagicMock()
        fake_opener.open.return_value = fake_response

        with patch("farmbot.batch_digest.urllib.request.build_opener", return_value=fake_opener):
            ok = send_discord_webhook(url, "Batch done " + "x" * DISCORD_CONTENT_LIMIT)

        assert ok is True
        fake_opener.open.assert_called_once()
        req, kwargs = fake_opener.open.call_args
        assert kwargs["timeout"] == WEBHOOK_TIMEOUT
        payload = json.loads(req[0].data.decode("utf-8"))
        assert len(payload["content"]) == DISCORD_CONTENT_LIMIT
        assert payload["content"].endswith("…")

    def test_rejects_redirect_and_scrubs_token_from_errors(self, caplog: pytest.LogCaptureFixture) -> None:
        fake_opener = MagicMock()
        fake_opener.open.side_effect = urllib.error.URLError(f"boom calling {VALID_WEBHOOK}")

        with (
            patch("farmbot.batch_digest.urllib.request.build_opener", return_value=fake_opener) as mock_build,
            caplog.at_level(logging.WARNING, logger="farmbot.batch_digest"),
        ):
            assert send_discord_webhook(VALID_WEBHOOK, "hello") is False

        handler = mock_build.call_args[0][0]
        with pytest.raises(OSError, match="redirect rejected"):
            handler.redirect_request(None, None, 302, "Found", {}, "https://evil.example.com")

        assert VALID_TOKEN not in caplog.text
        assert VALID_WEBHOOK not in caplog.text
        assert "<redacted-webhook>" in caplog.text
