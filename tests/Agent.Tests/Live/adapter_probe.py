"""Drive the fork's windows_agent adapter against a connected agent (#33).

Run from the server's ``src`` directory with the server's Python environment:

    python adapter_probe.py '{"device": 1, "share_id": "s-…", "action": "list"}'

Actions (one per call, the answer is one JSON object on stdout):

- ``changes``: ``{"cursor": null | "…"}`` → all pages of ``adapter.changes``:
  ``{"events": [{"type", "path", "external_id", "size", "sha256", "old_path"}],
  "cursor", "reset"}``
- ``fetch``: ``{"path", "external_id"?}`` → ``{"content_b64", "sha256"}``
- ``exists``: ``{"path", "external_id"?}`` → ``{"exists"}``
- ``upload``: ``{"folder", "name", "content_b64"}`` → ``{"item": {...}}``
- ``can_upload`` → ``{"can_upload"}``
- ``mode`` → ``{"knows_modes", "can_move", "can_delete", "removes_to"}``; a server
  before #192 knows no modes, one before #194 can't delete files of documents
- ``move``: ``{"path", "folder", "name"}`` → ``{"item": {...}}``
- ``delete``: ``{"path"}`` → ``{}`` (the content exists elsewhere)
- ``delete_document``: ``{"path"}`` → ``{"removed", "found"}``: what ``delete`` returned,
  and ``find_removed`` afterwards
- ``restore``: ``{"removed", "folder", "name"}`` → ``{"item": {...}}``
- ``purge``: ``{"removed"}`` → ``{}``
- ``list_folder``: ``{"folder"}`` → ``{"paths"}``

Errors are answered as ``{"error": "<exception class>", "message": "…"}``.
The probe uses only the adapter's public interface, like the sync and the
download proxy do; it never touches files itself.
"""

from __future__ import annotations

import base64
import dataclasses
import hashlib
import json
import os
import sys
import tempfile
from pathlib import Path


def _item(item) -> dict:
    return {
        "external_id": item.external_id,
        "path": item.path,
        "size": item.size,
        "sha256": item.sha256,
    }


def _source_item(request: dict):
    from sources.adapters import SourceItem

    path = request["path"]
    return SourceItem(external_id=request.get("external_id") or "path:" + path, path=path)


def run(request: dict) -> dict:
    from sources_windows_agent.adapter import WindowsAgentAdapter
    from sources_windows_agent.models import AgentShare

    share = AgentShare.objects.select_related("drive").get(
        device_id=request["device"],
        share_id=request["share_id"],
    )
    if share.drive is None:
        return {"error": "NoDrive", "message": "The share is not enabled"}
    adapter = WindowsAgentAdapter(share.drive)
    action = request["action"]

    if action == "changes":
        cursor = request.get("cursor")
        events, reset = [], False
        while True:
            batch = adapter.changes(cursor)
            reset = reset or batch.reset
            events.extend(
                {"type": str(e.type), "old_path": e.old_path, **_item(e.item)}
                for e in batch.events
            )
            cursor = batch.cursor
            if not batch.has_more:
                break
        return {"events": events, "cursor": cursor, "reset": reset}

    if action == "fetch":
        with adapter.fetch(_source_item(request)) as path:
            data = path.read_bytes()
        return {
            "content_b64": base64.b64encode(data).decode("ascii"),
            "sha256": hashlib.sha256(data).hexdigest(),
        }

    if action == "exists":
        return {"exists": adapter.exists(_source_item(request))}

    if action == "can_upload":
        return {"can_upload": adapter.can_upload()}

    if action == "upload":
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp) / request["name"]
            source.write_bytes(base64.b64decode(request["content_b64"]))
            item = adapter.upload(request["folder"], request["name"], source)
        return {"item": _item(item)}

    if action == "mode":
        if not hasattr(share, "mode"):
            return {"knows_modes": False, "can_move": False, "can_delete": False}
        can_delete = getattr(adapter.capabilities, "delete", False)
        return {
            "knows_modes": True,
            "can_move": adapter.may_move and adapter.capabilities.move,
            "can_delete": can_delete and adapter.may_delete,
            "removes_to": str(adapter.removes_to) if can_delete else None,
        }

    if action == "move":
        item = adapter.stat_path(request["path"])
        return {"item": _item(adapter.move(item, request["folder"], request["name"]))}

    if action == "delete":
        adapter.delete(adapter.stat_path(request["path"]))
        return {}

    if action == "delete_document":
        from sources.adapters import Removal

        item = adapter.stat_path(request["path"])
        removed = adapter.delete(item, reason=Removal.DOCUMENT)
        found = adapter.find_removed(item)
        return {"removed": dataclasses.asdict(removed), "found": dataclasses.asdict(found)}

    if action in {"restore", "purge"}:
        from sources.adapters import RemovedFile

        removed = RemovedFile(**request["removed"])
        if action == "purge":
            adapter.purge(removed)
            return {}
        return {"item": _item(adapter.restore(removed, request["folder"], request["name"]))}

    if action == "list_folder":
        return {"paths": [item.path for item in adapter.list_folder(request["folder"])]}

    return {"error": "UnknownAction", "message": action}


def main() -> int:
    sys.path.insert(0, os.getcwd())
    os.environ.setdefault("DJANGO_SETTINGS_MODULE", "paperless.settings")
    import django

    django.setup()
    request = json.loads(sys.argv[1])
    try:
        answer = run(request)
    except Exception as exc:  # reported to the test, which asserts on it
        answer = {"error": type(exc).__name__, "message": str(exc)}
    sys.stdout.write("\n@@PROBE@@" + json.dumps(answer) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
