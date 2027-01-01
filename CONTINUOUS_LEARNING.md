# Continuous learning on Windows

Run Start-Learning.cmd from this source checkout with Python, the repo dependencies, .NET 10 and Orca Flow installed. It builds the console, starts a monitor, and enables evolution and local aggregate sharing only for workers started from this console. It does not initiate battles. Close the monitor terminal to stop it. Run one monitor per checkout. To keep accounts isolated remove COC_EVOLUTION_SHARE from the launcher. Bot automation can result in account bans.

## What changes

COC_EVOLUTION=1 uses the SQLite learner instead of updating the legacy star_learner.json. Remove the flag and restart workers to revert. The legacy history is untouched. Confirm the intended farm and army before starting a worker. The engine can only vary parameters applicable to the current tactics. Tracking an event does not establish that the action caused a result.

Each farm stores evolution.sqlite3 beside its configured battle history. Valid results require stable stars and destruction, plus loot when required. The engine compares bounded changes to existing tactics in randomized matched pairs. A candidate needs at least 16 complete pairs and enough sequential evidence to advance. A fresh monitor compares a promoted version to its parent and can roll it back. Inconclusive trials expire without a promotion. Local aggregate sharing only influences which direction to try. See farmbot/evolution.py for exact bounds, expiry, evidence thresholds and schema.

## Operations

- python -m scripts.watch_learning monitors the root farm and instances/* every 30 seconds. For an external history directory run python -m scripts.learning_loop PATH/TO/star_learner.json --watch there. The path selects the directory even when legacy JSON is absent.
- python -m scripts.learning_loop star_learner.json --replay BATTLE_ID prints recorded decisions. This is event playback, not a physics simulator. Intelligence shows the latest timeline, recent strategy metrics, diagnostics and version history. Reports use up to 1,000 finished records. The SQLite database grows over time. Back it up with SQLite backup while workers are active.
- --agents enables Orca reviews on the monitor. One review per farm per day at most, after 500 readable results in the recent batch with a repeated diagnostic in at least 20. Source code may be sent to configured providers. The monitor launches Orca Flow without release mode on a separate checkout. Review branches never install themselves. A failed review can leave a worktree for inspection. Remove review-state.lock only after confirming no review is running.
- --train checks the existing farmbot.autotrain pipeline hourly. It requires verified splits, at least 40 new verified villages and a CUDA-ready training Python. Training uses the existing validation gates before model promotion. Enable attack.training_capture in each consenting test profile for new samples. Captures require human validation. The monitor does not label game screenshots or replace missing training tools.
- No monitor flag enables agents or training by default. The Windows launcher explicitly requests both. Keep local profiles, replay data and model datasets out of Git.

## Offline verification

Run python -m pytest -o addopts= -q tests/test_learning_loop.py tests/test_evolution.py and dotnet test dotnet/CocAutoplay.sln -m:1. Passing software checks does not establish better live results. Compare matched outcomes across comparable armies, goals, hero availability and base strength, including unread results and failures.


## Offline V5.2 evaluation

Run python -m scripts.vision_cycle --help for the separate V5.2 tool. It deduplicates captures and checks verified labels, split isolation and held-out detector metrics. Use only a trusted local trainer. Candidate generations and rollbacks are kept in an isolated store. The live watcher uses the existing training pipeline. It does not silently substitute this model family.
