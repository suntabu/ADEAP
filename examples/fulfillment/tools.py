"""Local inventory lookup and two transactional JSON outputs. No routing or scoring here."""
import json
from pathlib import Path


def register(host):
    fixture = Path(__file__).with_name("stock.json")
    host.dependency("stock.json", fixture)
    stock = json.loads(fixture.read_bytes())

    def lookup(args, files, evidence):
        return {"sku": args["sku"], "available": stock[args["sku"]]}, {}

    def record(args, files, evidence):
        return {"saved": True}, {
            "dispatch.json": {"orderId": args["orderId"], "action": args["action"]},
            "notice.json": {"orderId": args["orderId"], "code": args["code"]},
        }

    def consistent(artifacts, evidence):
        dispatch = artifacts.get("dispatch.json", {})
        notice = artifacts.get("notice.json", {})
        return {"linked": bool(dispatch.get("orderId")) and dispatch.get("orderId") == notice.get("orderId")}

    host.tool("urn:fulfillment:stock", "lookup_stock", "read", lookup)
    host.tool("urn:fulfillment:record", "record_order", "write", record)
    host.checker("linked-records", consistent)
