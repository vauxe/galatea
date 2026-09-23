"""Opt-in Linux live-provider checks. Never run as part of the ordinary suite."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import queue
import sqlite3
import subprocess
import threading
import time


REPO = Path(__file__).resolve().parents[1]
APP = REPO / "src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll"


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n")


class Host:
    def __init__(self, directory, workspace, log):
        self.directory = directory
        self.workspace = workspace
        self.log = log
        self.events = queue.Queue()
        self.serial = 0
        self.identity = None
        self.process = subprocess.Popen(
            ["dotnet", str(APP), "open"], cwd=workspace,
            env=dict(os.environ, XDG_DATA_HOME=str(directory.parent)),
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log,
            text=True, bufsize=1,
        )
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.reader.start()

    def read(self):
        for line in self.process.stdout:
            self.log.write(line)
            self.log.flush()
            try:
                self.events.put(json.loads(line))
            except ValueError:
                self.events.put({"kind": "problem", "text": "Invalid JSONL from host"})
        self.events.put(None)

    def send(self, event):
        self.process.stdin.write(json.dumps(event, ensure_ascii=False) + "\n")
        self.process.stdin.flush()

    def settled(self):
        with sqlite3.connect(self.directory / "store/agent.sqlite") as database:
            calls = database.execute("select count(*) from calls where state <> 'settled'").fetchone()[0]
            pending = database.execute("select count(*) from inputs where useful=1 and consumed_by is null and retired=0").fetchone()[0]
            return calls == 0 and pending == 0

    def exchange(self, prompt, budget=False):
        self.serial += 1
        identity = f"user-{time.time_ns()}-{self.serial}"
        self.send({"kind": "message", "id": identity, "session": "main", "text": prompt})
        replies = []
        started = time.monotonic()
        admitted = False
        while time.monotonic() - started < 180:
            try:
                event = self.events.get(timeout=0.2)
            except queue.Empty:
                if replies and self.settled():
                    return {"prompt": prompt, "replies": replies, "seconds": round(time.monotonic() - started, 2), "session": self.identity}
                continue
            if event is None:
                raise RuntimeError("Host exited before finishing the request")
            if event["kind"] == "accepted" and event.get("id") == identity:
                admitted = True
                self.identity = event["session"]
                if budget:
                    self.send({"kind": "control", "id": identity + "-budget", "session": "main", "control": "budget", "tokens": 60000})
            if event["kind"] == "problem":
                raise RuntimeError(event.get("text", "Protocol problem"))
            if event["kind"] == "call" and event.get("state") == "blocked":
                raise RuntimeError(event.get("problem", "Blocked Call"))
            if admitted and event["kind"] == "session" and event.get("state") == "paused":
                raise RuntimeError("Session paused before completion, possibly at its budget")
            if admitted and event["kind"] == "reply":
                replies.append(event["text"])
        raise TimeoutError("User request exceeded 180 seconds")

    def close(self):
        if self.process.poll() is None:
            self.process.stdin.close()
            try:
                self.process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()
        self.reader.join(timeout=5)


def prepare(root, name, model):
    work = root / name / "workspace"
    data = root / name / "data" / "galatea"
    work.mkdir(parents=True)
    data.mkdir(parents=True)
    write_json(data / "config.json", {
        "model": {"kind": "openai-responses", "model": model, "key_env": "OPENAI_API_KEY",
                  "max_tokens": 2048, "reasoning_effort": "low"},
        "tools": {"local": {"root": str(work)}},
        "limits": {"max_attempts": 1, "max_output_repairs": 1, "attempt_timeout_ms": 60000},
    })
    return work, data


def usage(data):
    result = {"input_tokens": 0, "output_tokens": 0, "cached_input_tokens": 0, "cache_write_tokens": 0, "unknown_usage_attempts": 0, "unknown_cache_write_attempts": 0}
    with sqlite3.connect(data / "store/agent.sqlite") as database:
        result["calls"] = database.execute("select kind,state,count(*) from calls group by kind,state").fetchall()
        for (raw,) in database.execute("select a.metadata from attempts a join calls c on c.id=a.call_id where c.kind='model'"):
            metadata = json.loads(raw)

            recorded = metadata.get("usage")
            if recorded and recorded.get("cacheWriteTokens") is not None:
                result["cache_write_tokens"] += recorded["cacheWriteTokens"]
            else:
                result["unknown_cache_write_attempts"] += 1
            if not recorded or recorded.get("inputTokens") is None or recorded.get("outputTokens") is None:
                result["unknown_usage_attempts"] += 1
                continue
            result["input_tokens"] += recorded["inputTokens"]
            result["output_tokens"] += recorded["outputTokens"]
            result["cached_input_tokens"] += recorded.get("cacheReadTokens") or 0
    return result


def orders_scenario(root, model):
    work, data = prepare(root, "orders", model)
    original = [
        {"id": "A1", "customer": "Alice", "quantity": 2, "unit_price_cents": 1200, "status": "paid"},
        {"id": "A2", "customer": "Bob", "quantity": 3, "unit_price_cents": 300, "status": "paid"},
        {"id": "A3", "customer": "Alice", "quantity": 1, "unit_price_cents": 1200, "status": "cancelled"},
        {"id": "A4", "customer": "Chen", "quantity": 1, "unit_price_cents": 5000, "status": "paid"},
        {"id": "A5", "customer": "Bob", "quantity": 2, "unit_price_cents": 300, "status": "refunded"},
    ]
    write_json(work / "orders.json", original)
    write_json(root / "orders/fixture.json", original)
    results = []
    checks = []

    def grade(expected, name):
        actual = json.loads((work / "report.json").read_text())
        checks.append({"name": name, "passed": actual == expected, "expected": expected, "actual": actual})
        write_json(root / "orders" / (name + ".json"), actual)

    with (root / "orders/events.jsonl").open("w") as log:
        host = Host(data, work, log)
        try:
            results.append(host.exchange(
                "请读取工作目录中的 orders.json，帮我生成订单统计 report.json，只统计 status 为 paid 的订单。"
                "金额单位为分。文件格式为 {\"order_count\":整数,\"units\":整数,\"total_cents\":整数}。"
                "不要改源数据；实际写入文件并重新读取核对，完成后用中文简短说明。", budget=True))
            grade({"order_count": 3, "units": 6, "total_cents": 8300}, "initial")
            checks.append({"name": "initial_source_unchanged", "passed": json.loads((work / "orders.json").read_text()) == original})
            results.append(host.exchange(
                "A2 发生了整单退款，请把源文件对应订单的状态改成 refunded，并按刚才的口径更新报告。"
                "报告还要增加 by_customer 字段，值是客户姓名到该客户金额合计的 JSON 对象；其他字段保留。重新读取核对结果。"))
            grade({"order_count": 2, "units": 3, "total_cents": 7400, "by_customer": {"Alice": 2400, "Chen": 5000}}, "refund")
            revised = [dict(order, status="refunded") if order["id"] == "A2" else order for order in original]
            checks.append({"name": "refund_source", "passed": json.loads((work / "orders.json").read_text()) == revised})
            session = host.identity
        finally:
            host.close()
        host = Host(data, work, log)
        try:
            results.append(host.exchange(
                "新增订单 A6：customer 为 Dora，quantity 为 3，unit_price_cents 为 1200，status 为 paid。"
                "请加入源文件，沿用我们之前约定的统计口径和完整报告格式更新报告，再读取核对。"))
            checks.append({"name": "same_session_after_restart", "passed": host.identity == session})
            grade({"order_count": 3, "units": 6, "total_cents": 11000, "by_customer": {"Alice": 2400, "Chen": 5000, "Dora": 3600}}, "restart")
            expected = revised + [{"id": "A6", "customer": "Dora", "quantity": 3, "unit_price_cents": 1200, "status": "paid"}]
            checks.append({"name": "restart_source", "passed": json.loads((work / "orders.json").read_text()) == expected})
            answer = host.exchange("回顾我们之前的对话：我最初要求只统计哪种状态？后来明确要求退款的是哪单？不要调用工具，只回复 状态,订单号。")
            results.append(answer)
            checks.append({"name": "conversation_recall", "passed": "paid,A2" in "".join(answer["replies"]).replace(" ", "").replace("，", ",")})
        finally:
            host.close()
    return {"passed": all(check["passed"] for check in checks), "checks": checks, "rounds": results, "usage": usage(data)}


def pricing_scenario(root, model):
    work, data = prepare(root, "pricing", model)
    fixture = "let total prices = List.sum prices / float prices.Length\n"
    (work / "Pricing.fsx").write_text(fixture)
    (work / "README.md").write_text("Pricing.total should return the sum; an empty list returns 0.0.\n")
    (root / "pricing/fixture.fsx").write_text(fixture)
    results = []

    def grade(name, extra):
        driver = root / "pricing" / (name + ".fsx")
        driver.write_text('#load ' + json.dumps(str(work / "Pricing.fsx")) + '\n'
                          'for values, expected in [ [], 0.0; [2.5], 2.5; [1.0; 2.0; -0.5], 2.5 ] do\n'
                          '    if Pricing.total values <> expected then failwith "Incorrect total"\n' + extra)
        result = subprocess.run(["dotnet", "fsi", "--exec", str(driver)], cwd=work, text=True, capture_output=True, timeout=30)
        (root / "pricing" / (name + ".log")).write_text(result.stdout + result.stderr)
        assert result.returncode == 0, f"{name}: independent F# checks failed"

    with (root / "pricing/events.jsonl").open("w") as log:
        host = Host(data, work, log)
        try:
            results.append(host.exchange(
                "请检查 README.md 和 Pricing.fsx，修复 total 的实现，使之符合 README 的要求，保留函数名。"
                "实际修改文件并重新读取确认，简要解释问题。当前没有 shell 工具，不要声称运行了测试。", budget=True))
            grade("fix", "")
            results.append(host.exchange(
                "保留刚才修复的 total，再增加 totalAfterDiscount discountRate prices，表示先求总价，再打折。"
                "discountRate 是 0 到 1 的 float，0.1 表示减去 10%。越界值应抛出 ArgumentException。"
                "请更新 Pricing.fsx，并保持 README 不变；不要声称运行了测试。"))
            grade("discount", 'if abs (Pricing.totalAfterDiscount 0.1 [10.0; 20.0] - 27.0) > 1e-9 then failwith "Discount mismatch"\n'
                  'if Pricing.totalAfterDiscount 0.5 [] <> 0.0 then failwith "Empty mismatch"\n'
                  'for rate in [-0.1; 1.1] do\n'
                  '    let rejected = try Pricing.totalAfterDiscount rate [10.0] |> ignore; false with :? System.ArgumentException -> true\n'
                  '    if not rejected then failwith "Missing validation"\n')
            assert (work / "README.md").read_text() == "Pricing.total should return the sum; an empty list returns 0.0.\n", "README changed"
        finally:
            host.close()
    return {"passed": True, "rounds": results, "usage": usage(data)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--model", default="gpt-6-luna")
    args = parser.parse_args()
    if not os.environ.get("OPENAI_API_KEY", "").strip():
        parser.error("OPENAI_API_KEY is required")
    if not APP.is_file():
        parser.error("Build Galatea.App first")
    if not __import__("sys").platform.startswith("linux"):
        parser.error("This runner uses Linux XDG isolation")
    root = args.output.resolve()
    root.mkdir(parents=True, exist_ok=False)
    summary = {"model": args.model, "reasoning_effort": "low", "trials_per_scenario": 1,
               "revision": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip(),
               "app_sha256": hashlib.sha256(APP.read_bytes()).hexdigest(),
               "runner_sha256": hashlib.sha256(Path(__file__).read_bytes()).hexdigest(), "scenarios": {}}
    started = time.monotonic()
    try:
        for name, scenario in [("orders", orders_scenario), ("pricing", pricing_scenario)]:
            print("Running " + name, flush=True)
            try:
                summary["scenarios"][name] = scenario(root, args.model)
            except Exception as error:
                summary["scenarios"][name] = {"passed": False, "failure": str(error).replace(os.environ["OPENAI_API_KEY"], "[redacted]")}
                data = root / name / "data/galatea"
                if (data / "store/agent.sqlite").exists():
                    summary["scenarios"][name]["usage"] = usage(data)
            print(name + (" passed" if summary["scenarios"][name]["passed"] else " failed"), flush=True)
        summary["passed"] = all(result["passed"] for result in summary["scenarios"].values())
    except (Exception, KeyboardInterrupt) as error:
        summary["passed"] = False
        summary["failure"] = str(error).replace(os.environ["OPENAI_API_KEY"], "[redacted]")
    finally:
        summary["elapsed_seconds"] = round(time.monotonic() - started, 2)
        write_json(root / "summary.json", summary)
    print(json.dumps(summary, ensure_ascii=False, indent=2), flush=True)
    return 0 if summary["passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
