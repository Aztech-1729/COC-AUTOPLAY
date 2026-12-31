"""Claiming a Supercell reward-link voucher in the game (ported from BilinP/COCFARM fea19a31).

Strictly validates ``reward.kind == "voucher"`` and ``rewards.safe(kind, url)``
(``https://link.clashofclans.com/...action=voucher&code=<UUID>`` only) before
opening any link on the emulator. Degrades safely (``can_claim(game) == False``)
when voucher templates or ``device.open_link`` are unavailable.
"""

from __future__ import annotations

import logging

from farmbot import rewards
from farmbot.game import Game, T

log = logging.getLogger(__name__)

# Template keys (optional until cropped/supplied; can_claim() returns False if missing).
VOUCHER_TITLE = "buttons/voucher/title"
VOUCHER_CLAIM = "buttons/voucher/claim"
VOUCHER_RECEIVED = "buttons/voucher/received"
VOUCHER_FAILED = "buttons/voucher/failed"
VOUCHER_ALREADY = "buttons/voucher/already"
VOUCHER_EXPIRED = "buttons/voucher/expired"
VOUCHER_WRONG = "buttons/voucher/wrong"

NEEDED = (
    VOUCHER_TITLE,
    VOUCHER_CLAIM,
    VOUCHER_RECEIVED,
    VOUCHER_FAILED,
    VOUCHER_ALREADY,
    VOUCHER_EXPIRED,
    VOUCHER_WRONG,
    T.OKAY,
)
WHY = {
    VOUCHER_ALREADY: rewards.ALREADY,
    VOUCHER_EXPIRED: rewards.EXPIRED,
    VOUCHER_WRONG: rewards.WRONG,
}

OPEN_WAIT = 12.0
ANSWER_WAIT = 12.0
POLL = 0.4
SETTLE = 0.6


def can_claim(game: Game) -> bool:
    """Return True only when ``open_link`` and every voucher template exist."""
    return getattr(game.device, "open_link", None) is not None and all(game.has(name) for name in NEEDED)


def _wait(game: Game, names: tuple[str, ...], timeout: float) -> str | None:
    until = game.clock() + timeout
    while True:
        game.refresh()
        for name in names:
            if game.find(name) is not None:
                return name
        if game.clock() >= until:
            return None
        game.wait(POLL)


def claim(game: Game, reward: rewards.Reward, package: str) -> str:
    """Open a validated Supercell voucher link in-game and return a ``rewards.ENDS`` status."""
    if reward.kind != rewards.VOUCHER or not rewards.safe(reward.kind, reward.url):
        raise ValueError("not one of Supercell's voucher links")
    game.device.open_link(reward.url, package)
    seen = _wait(game, (VOUCHER_TITLE, VOUCHER_FAILED), OPEN_WAIT)
    if seen is None:
        return rewards.NOTHING
    game.wait(SETTLE)
    if seen == VOUCHER_TITLE:
        game.refresh()
        if not game.click(VOUCHER_CLAIM):
            raise RuntimeError("the reward's Claim button wasn't found")
        seen = _wait(game, (VOUCHER_RECEIVED, VOUCHER_FAILED), ANSWER_WAIT)
        if seen is None:
            return rewards.NOTHING
        game.wait(SETTLE)
    game.refresh()
    if seen == VOUCHER_RECEIVED:
        ended = rewards.CLAIMED
    else:
        ended = next((why for name, why in WHY.items() if game.find(name) is not None), rewards.REFUSED)
    game.click(T.OKAY)
    game.wait(SETTLE)
    return ended
