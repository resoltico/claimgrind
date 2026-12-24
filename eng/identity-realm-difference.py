"""State where two Keycloak realm exports differ, leaving out what every realm has of its own.

Usage: identity-realm-difference.py FRESH UPDATED. Exits 1 and names the differences, if any.
"""

import json
from pathlib import Path
import sys


def comparable(realm):
    """The realm by name instead of by identifier, without its secrets, keys and last sign-out."""
    realm.pop("notBefore", None)
    for key in realm["components"]["org.keycloak.keys.KeyProvider"]:
        key["config"] = {name: key["config"].get(name) for name in ("algorithm", "priority")}
    flows = {flow["id"]: flow["alias"] for flow in realm["authenticationFlows"]}
    for client in realm["clients"]:
        client["authenticationFlowBindingOverrides"] = {
            use: flows[flow] for use, flow in client.get("authenticationFlowBindingOverrides", {}).items()
        }
        # Earlier releases left these to Keycloak, and an update keeps scopes an operator may use.
        # Offline access is the one it must withhold.
        client["optionalClientScopes"] = [
            scope for scope in client.get("optionalClientScopes", []) if scope == "offline_access"
        ]
        client.get("attributes", {}).pop("client.secret.creation.time", None)
    return named(realm)


def named(value):
    if isinstance(value, dict):
        return {
            key: named(item) for key, item in value.items() if key not in {"id", "containerId", "secret"}
        }
    if isinstance(value, list):
        items = [named(item) for item in value]
        return sorted(items, key=lambda item: json.dumps(item, sort_keys=True))
    return value


def differences(fresh, updated, path="realm"):
    if isinstance(fresh, dict) and isinstance(updated, dict):
        for key in sorted(fresh.keys() | updated.keys()):
            yield from differences(fresh.get(key), updated.get(key), f"{path}.{key}")
    elif isinstance(fresh, list) and isinstance(updated, list):
        for name, items, others in (("fresh", fresh, updated), ("updated", updated, fresh)):
            for item in items:
                if item not in others:
                    yield f"{path}, only in the {name} realm: {json.dumps(item, sort_keys=True)[:300]}"
    elif fresh != updated:
        yield f"{path}: {json.dumps(fresh)[:300]} in the fresh realm, {json.dumps(updated)[:300]} in the updated one"


def main():
    fresh, updated = (comparable(json.loads(Path(path).read_bytes())) for path in sys.argv[1:3])
    found = list(differences(fresh, updated))
    for difference in found:
        print(difference)
    return 1 if found else 0


if __name__ == "__main__":
    sys.exit(main())
