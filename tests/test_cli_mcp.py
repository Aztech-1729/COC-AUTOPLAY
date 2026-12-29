"""Unit tests for the ``farmbot mcp`` CLI subcommand."""

from __future__ import annotations

import subprocess
import sys

import pytest

from farmbot import cli, mcp_server


def test_mcp_subcommand_parses():
    args = cli.build_parser().parse_args(["mcp"])
    assert args.command == "mcp"
    assert args.func is cli.cmd_mcp


def test_mcp_subcommand_in_help(capsys):
    with pytest.raises(SystemExit) as exc:
        cli.build_parser().parse_args(["--help"])
    assert exc.value.code == 0
    out = capsys.readouterr().out
    assert "mcp" in out
    assert "MCP stdio server" in out


def test_mcp_dispatches_to_server_main(monkeypatch):
    calls: list[str] = []
    monkeypatch.setattr(mcp_server, "main", lambda: calls.append("main"))

    rc = cli.main(["mcp"])

    assert rc == 0
    assert calls == ["main"]


def test_mcp_does_not_enable_file_logging(monkeypatch):
    logged: list[str] = []
    calls: list[str] = []
    monkeypatch.setattr(cli, "log_to_file", lambda path: logged.append(path))
    monkeypatch.setattr(mcp_server, "main", lambda: calls.append("main"))

    rc = cli.main(["mcp"])

    assert rc == 0
    assert calls == ["main"]
    assert logged == []


def test_mcp_import_is_lazy():
    """Importing farmbot.cli must not eagerly import farmbot.mcp_server."""
    proc = subprocess.run(
        [
            sys.executable,
            "-c",
            "import sys, farmbot.cli; print('farmbot.mcp_server' in sys.modules)",
        ],
        capture_output=True,
        text=True,
        check=True,
    )
    assert proc.stdout.strip() == "False"


def test_python_m_farmbot_mcp_help():
    proc = subprocess.run(
        [sys.executable, "-m", "farmbot", "--help"],
        capture_output=True,
        text=True,
        check=True,
    )
    assert "mcp" in proc.stdout
    assert "MCP stdio server" in proc.stdout


def test_mcp_stdout_clean_before_dispatch(monkeypatch, capsys):
    def fake_main() -> None:
        # Must run without cli.main having emitted any stray stdout bytes.
        assert capsys.readouterr().out == ""

    monkeypatch.setattr(mcp_server, "main", fake_main)

    assert cli.main(["mcp"]) == 0
