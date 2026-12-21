"""Control definitions for the offline Unity and itinerary regression suite."""
from hashlib import sha256

PROFILE = "urn:adeap:live-window:2"
PROMPTS = {
    "worker-a": (
        "You are developer A for a small Unity EditMode fixture. Repair InteractionCooldown so the first interaction "
        "succeeds, interactions before the full cooldown fail, and a subsequent interaction exactly at the interval "
        "is accepted. Base the interval on the most recent successful interaction. Keep the namespace, public API "
        "and Unity serialization. Keep the code self-contained: no file, network, thread, process, editor or reflection "
        "APIs. Return one JSON object with the single key code and the entire C# source as its string value."
    ),
    "worker-b": (
        "You are the replacement Unity developer after the original developer stopped. Use the actual recovered source "
        "below. Make sure the first interaction succeeds, any interaction strictly before the cooldown expires fails, "
        "and the next interaction at the exact boundary succeeds. Each successful interaction starts a fresh cooldown; "
        "rejected attempts do not change the boundary. Keep the namespace, public API and Unity serialization. Keep the "
        "code self-contained: no file, network, thread, process, editor or reflection APIs. Return one JSON object with "
        "the single key code and the entire C# source as its string value."
    ),
    "itinerary": (
        'Plan two days in Hangzhou. Keep day two afternoon free. Do not book or look up schedules. '
        'Return only JSON with city="杭州", bookings=[], unverified=["交通","开放时间"], and days in order. '
        'Each day has only day (1 or 2), morning (one place in an array), afternoon (["休息"] on day 1, [] on day 2). '
        'Use two distinct morning places from 西湖、浙江省博物馆、西溪湿地、灵隐寺.'
    ),
}
TRIP = {"city": "杭州", "places": ["西湖", "浙江省博物馆", "西溪湿地", "灵隐寺"], "days": 2,
        "unverified": ["交通", "开放时间"], "bookings": [], "afternoons": [["休息"], []]}



def digest_file(path):
    with path.open("rb") as stream:
        checksum = sha256()
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            checksum.update(block)
    return "sha256:" + checksum.hexdigest()
