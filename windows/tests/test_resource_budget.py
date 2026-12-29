import asyncio
import json
import threading

from core import resource_budget as budget


def test_local_owner_and_clamping(tmp_path, monkeypatch):
    monkeypatch.setenv("OMNI_STATE_DIR", str(tmp_path))
    monkeypatch.setenv("OMNI_BUDGET_OWNER", "12")
    file = tmp_path / "resource-budget.json"
    for body in ["{", json.dumps(dict(owner=11, parse=1, ffmpeg=1))]:
        file.write_text(body)
        assert budget.limits() == (3, 2)
    file.write_text(json.dumps(dict(owner=12, parse=1000, ffmpeg=0)))
    assert budget.limits() == (8, 1)
    file.write_text(json.dumps(dict(owner=12, parse=4, ffmpeg=2)))
    assert budget.limits() == (4, 2)


def test_shared_slots_release_on_cancellation(monkeypatch):
    monkeypatch.setattr(budget, "limits", lambda: (1, 1))
    gate = budget.Admission(1)

    async def run():
        cancel = threading.Event()
        with gate.sync_slot():
            async def waiting():
                async with gate.slot(cancel):
                    raise AssertionError("oversubscribed")

            pending = asyncio.create_task(waiting())
            await asyncio.sleep(0)
            cancel.set()
            result = await asyncio.gather(pending, return_exceptions=True)
            assert isinstance(result[0], asyncio.CancelledError)
            assert gate.active == 1
        async with gate.slot():
            assert gate.active == 1
        assert gate.active == 0

    asyncio.run(run())
