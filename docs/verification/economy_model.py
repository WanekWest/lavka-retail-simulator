"""Reproducible design simulation. Uses only the Python standard library."""
import argparse
import hashlib
import json
from statistics import median
from collections import Counter, deque
from dataclasses import dataclass, field
from pathlib import Path

BASE = Path(__file__).resolve().parent.parent
CFG = json.loads((BASE / "config/economy.json").read_text(encoding='utf-8'))
ITEMS = {p["id"]: p for p in CFG["products"]}
DAY = CFG["clock"]["tradeMinutesPerDay"]
SEED = 4815


def draw(seed, site, minute, channel, limit):
    key = f"{seed}/{site}/{minute}/{channel}".encode()
    return int.from_bytes(hashlib.sha256(key).digest()[:8], "big") % limit


def ceildiv(x, y):
    return (x + y - 1) // y


@dataclass
class Site:
    name: str
    stage: str
    cash: int = 0
    debt: int = 0
    paused: bool = False
    active_today: bool = True
    stock: Counter = field(default_factory=Counter)
    orders: list = field(default_factory=list)
    queue: deque = field(default_factory=deque)
    ready: int = 0
    forecast: dict = field(default_factory=dict)
    eligible: dict = field(default_factory=dict)
    sample_count: Counter = field(default_factory=Counter)
    observed: Counter = field(default_factory=Counter)
    metrics: Counter = field(default_factory=Counter)
    profit_today: int = 0
    profitable_shop_days: int = 0
    entries: list = field(default_factory=list)
    work_due: int = -1
    work_day: int = -1

    def products(self):
        return [k for k, p in ITEMS.items() if self.stage != "kiosk" or p["stage"] == "kiosk"]

    def unlock(self, day):
        for k in self.products():
            if k not in self.forecast:
                self.forecast[k] = ITEMS[k]["prior"] * 100
                self.eligible[k] = day

    def reserve(self):
        return sum(q * ITEMS[k]["cost"] for _, k, q in self.orders)

    def free(self):
        return self.cash - self.reserve()

    def post(self, minute, kind, cash=0, item=None, units=0, profit=0, debt=0):
        self.entries.append((minute, kind, cash, item, units, profit, debt))
        self.cash += cash
        self.profit_today += profit
        self.debt += debt
        if item:
            self.stock[item] += units
        assert self.free() >= 0 and self.debt >= 0 and min(self.stock.values(), default=0) >= 0

    def check(self):
        assert self.cash == sum(row[2] for row in self.entries)
        assert self.debt == sum(row[6] for row in self.entries)
        for k in self.products():
            assert self.stock[k] == sum(row[4] for row in self.entries if row[3] == k)
        assert sum(self.stock.values()) + sum(q for _, _, q in self.orders) <= CFG["stages"][self.stage]["capacityUnits"]

    def settle(self, minute):
        amount = min(self.free(), self.debt)
        if amount:
            self.post(minute, "arrears_payment", cash=-amount, debt=-amount)

    def order(self, minute, k, want):
        incoming = sum(q for _, _, q in self.orders)
        room = CFG["stages"][self.stage]["capacityUnits"] - sum(self.stock.values()) - incoming
        qty = min(want, room, self.free() // ITEMS[k]["cost"])
        if qty:
            self.orders.append((minute + CFG["deliveryMinutes"], k, qty))
            self.metrics["orders"] += 1
        if qty < want:
            self.metrics["orders_limited_or_skipped"] += 1
        return qty

    def close(self, minute, enable_learning):
        self.metrics["queue_loss"] += sum(q for _, _, q, _ in self.queue)
        self.queue.clear()
        self.ready = minute
        if self.active_today:
            fee = CFG["stages"][self.stage]["operatingCost"]
            self.post(minute, "operating_expense", profit=-fee, debt=fee)
            self.settle(minute)
            if self.stage == "shop" and self.profit_today > 0:
                self.profitable_shop_days += 1
        day = minute // DAY - 1
        for k in self.products():
            if enable_learning and self.active_today and day >= self.eligible[k]:
                weights = CFG["trainingWeight"]
                weighted = weights["old"] * self.forecast[k] + weights["observed"] * 100 * self.observed[k]
                self.forecast[k] = (weighted + weights["divisor"] // 2) // weights["divisor"]
                self.sample_count[k] += 1
        self.observed.clear()
        self.profit_today = 0
        self.paused = self.paused or bool(self.debt)
        self.active_today = not self.paused
        self.check()

    def reset(self, minute):
        for k in self.products():
            self.forecast[k] = ITEMS[k]["prior"] * 100
            self.eligible[k] = minute // DAY + 1
        self.sample_count.clear()
        self.observed.clear()

    def try_work(self, minute):
        rec = CFG["recovery"]
        if self.work_due >= 0 or self.work_day == minute // DAY:
            return False
        if not self.paused and self.free() >= rec["lowAvailableCash"]:
            return False
        self.work_due = minute + rec["workMinutes"]
        self.work_day = minute // DAY
        return True

    def due(self, minute):
        due = [o for o in self.orders if o[0] == minute]
        self.orders = [o for o in self.orders if o[0] != minute]
        for _, k, q in due:
            self.post(minute, "delivery", cash=-q * ITEMS[k]["cost"], item=k, units=q)
        if self.work_due == minute:
            self.post(minute, "outside_work_contribution", cash=CFG["recovery"]["outsideWorkContribution"])
            self.work_due = -1
            self.settle(minute)

    def run(self, minute, seed, price_pct, auto):
        self.due(minute)
        if self.paused:
            return
        stage = CFG["stages"][self.stage]
        while self.queue and self.queue[0][0] <= minute:
            self.metrics["queue_loss"] += self.queue.popleft()[2]
        slot = minute % DAY
        traffic = next(p for lo, hi, p in CFG["traffic"]["periods"] if lo <= slot < hi)
        if draw(seed, self.name, minute, "entry", 10000) < stage["visitsPer100Minutes"] * traffic:
            keys = self.products()
            ticket = draw(seed, self.name, minute, "sku", sum(ITEMS[k]["weight"] for k in keys))
            for k in keys:
                ticket -= ITEMS[k]["weight"]
                if ticket < 0:
                    break
            p = ITEMS[k]
            price = max(p["cost"], (p["reference"] * price_pct + 50) // 100)
            qty = 1 + int(draw(seed, self.name, minute, "basket", 100) < CFG["traffic"]["twoUnitBasketPercent"])
            # Compare integer products directly. Chance in basis points; no floating-point arithmetic.
            price_cfg = CFG["price"]
            # Nearest basis point, with midpoint rounded away from zero for signed change.
            numerator = (price - p["reference"]) * p["elasticity"] * 100
            change = (abs(numerator) + p["reference"] // 2) // p["reference"]
            prob = price_cfg["referenceAcceptancePercent"] * 100 - (change if numerator >= 0 else -change)
            prob = max(price_cfg["minAcceptancePercent"] * 100, min(price_cfg["maxAcceptancePercent"] * 100, prob))
            if draw(seed, self.name, minute, "accept", 10000) < prob:
                self.observed[k] += qty
                self.metrics["requested"] += qty
                if len(self.queue) < stage["waitingPlaces"]:
                    self.queue.append((minute + stage["patienceMinutes"], k, qty, price))
                else:
                    self.metrics["queue_loss"] += qty
            else:
                self.metrics["price_refused_units"] += qty
        if self.queue and minute >= self.ready:
            _, k, wanted, price = self.queue.popleft()
            sold = min(self.stock[k], wanted)
            if sold:
                self.post(minute, "sale", cash=sold * price, item=k, units=-sold,
                          profit=sold * (price - ITEMS[k]["cost"]))
                self.metrics["sold"] += sold
            self.metrics["stockout"] += wanted - sold
            self.ready = minute + stage["serviceMinutes"]
        if auto and minute % CFG["ruleIntervalMinutes"] == 0:
            for k in self.products():
                threshold = ceildiv(ITEMS[k]["prior"], 4)
                position = self.stock[k] + sum(q for _, sku, q in self.orders if sku == k)
                if position <= threshold:
                    target = max(threshold + 1, ceildiv(self.forecast[k] * CFG["ruleCoveragePercentDefault"], 10000))
                    self.order(minute, k, target - position)


class World:
    def __init__(self, seed=SEED, auto=True, price_pct=100, grow=True):
        self.seed, self.auto, self.price_pct, self.grow = seed, auto, price_pct, grow
        self.minute = self.owner = 0
        self.events = []
        first = Site("home", "kiosk")
        first.unlock(0)
        first.post(0, "opening_cash", cash=CFG["startCash"])
        for k in first.products():
            first.post(0, "opening_stock", item=k, units=ITEMS[k]["openingStock"])
        self.sites = [first]

    def advance(self, minutes):
        for m in range(self.minute, self.minute + minutes):
            for site in self.sites:
                site.run(m, self.seed, self.price_pct, self.auto)
            if (m + 1) % DAY == 0:
                for site in self.sites:
                    site.close(m + 1, True)
                if self.grow:
                    self.expand(m + 1)
        self.minute += minutes

    def withdrawable(self, site):
        expenses = CFG["stages"][site.stage]["operatingCost"] if site.active_today else 0
        accumulated = sum(r[5] for s in self.sites for r in s.entries)
        previous = -sum(r[2] for s in self.sites for r in s.entries if r[1] == "owner_withdrawal")
        return max(0, min(site.free() - expenses - site.debt, accumulated - previous))

    def withdraw(self, site, amount):
        if amount <= 0 or amount > self.withdrawable(site):
            return False
        site.post(self.minute, "owner_withdrawal", cash=-amount)
        self.owner += amount
        return True

    def redeposit(self, site, amount):
        if amount <= 0 or amount > self.owner:
            return False
        site.post(self.minute, "owner_redeposit", cash=amount)
        self.owner -= amount
        site.settle(self.minute)
        return True

    def expand(self, m):
        first = self.sites[0]
        day = m // DAY
        up, net = CFG["upgrade"], CFG["network"]
        if first.paused or first.debt:
            return
        if first.stage == "kiosk" and day >= up["days"] and first.metrics["sold"] >= up["unitsSold"]:
            if first.free() >= up["expense"] + up["minRemainingCash"]:
                first.post(m, "fitout", cash=-up["expense"], profit=-up["expense"])
                first.stage = "shop"
                first.unlock(day)
                self.events.append({"event": "shop", "completed_days": day})
        elif len(self.sites) == 1 and first.profitable_shop_days >= net["profitableShopDays"] and first.metrics["sold"] >= net["chainUnitsSold"]:
            if first.free() >= net["expense"] + net["branchCapital"] + net["minRemainingCash"]:
                first.post(m, "branch_fitout", cash=-net["expense"], profit=-net["expense"])
                first.post(m, "transfer_out", cash=-net["branchCapital"])
                other = Site("station", "branch")
                other.post(m, "transfer_in", cash=net["branchCapital"])
                other.unlock(day)
                self.sites.append(other)
                self.events.append({"event": "network", "completed_days": day})

    def summary(self):
        entries = [r for s in self.sites for r in s.entries]
        counts = sum((s.metrics for s in self.sites), Counter())
        waiting = sum(q for s in self.sites for _, _, q, _ in s.queue)
        assert counts["requested"] == counts["sold"] + counts["stockout"] + counts["queue_loss"] + waiting
        for s in self.sites:
            s.check()
        assert sum(r[2] for r in entries if r[1].startswith("transfer_")) == 0
        assert self.owner == -sum(r[2] for r in entries if r[1] in ("owner_withdrawal", "owner_redeposit"))
        # Trading equity at fixed unit cost. The income statement must bridge opening capital
        # to net assets; fitout is expensed, internal transfers net to zero.
        owners_capital = sum(r[2] for r in entries if r[1] in ("opening_cash", "outside_work_contribution"))
        opening_stock = sum(r[4] * ITEMS[r[3]]["cost"] for r in entries if r[1] == "opening_stock")
        assets = sum(s.cash - s.debt + sum(q * ITEMS[k]["cost"] for k, q in s.stock.items()) for s in self.sites)
        assert assets + self.owner == owners_capital + opening_stock + sum(r[5] for r in entries)
        return {"elapsed_minutes": self.minute, "milestones": self.events,
                "cash_kopecks": [s.cash for s in self.sites],
                "reserved_kopecks": [s.reserve() for s in self.sites],
                "stock_units": [sum(s.stock.values()) for s in self.sites],
                "arrears_kopecks": [s.debt for s in self.sites],
                "revenue_kopecks": sum(r[2] for r in entries if r[1] == "sale"),
                "profit_kopecks": sum(r[5] for r in entries),
                "ledger_rows": len(entries), "wallet_kopecks": self.owner, "metrics": dict(counts)}


def catch_up(world, absent_seconds, paused=False):
    clock = CFG["clock"]
    absent_seconds = max(0, absent_seconds)
    credited = 0 if paused else min(absent_seconds, clock["offlineCapWallSeconds"])
    world.advance(credited * DAY // clock["wallSecondsPerDayAt1x"])
    return {"absent_seconds": absent_seconds, "credited_seconds": credited,
            "omitted_seconds": absent_seconds - credited, "elapsed_trade_minutes": world.minute}


def evaluate():
    runs = {}
    for name, options in (("baseline", {}), ("no_reorders", {"auto": False}),
                          ("double_prices", {"price_pct": 200})):
        world = World(**options)
        world.advance(10 * DAY)
        runs[name] = world.summary()
    for fixed_price in (100, 200):
        trial = World(price_pct=fixed_price, grow=False)
        trial.advance(10 * DAY)
        runs[f"kiosk_only_price_{fixed_price}"] = trial.summary()
    assert runs["kiosk_only_price_100"]["profit_kopecks"] > runs["kiosk_only_price_200"]["profit_kopecks"]
    wallet_trial = World(grow=False)
    home = wallet_trial.sites[0]
    assert not wallet_trial.withdraw(home, 1)
    wallet_trial.advance(2 * DAY)
    prior = wallet_trial.summary()
    allowance = wallet_trial.withdrawable(home)
    assert allowance >= 10000 and not wallet_trial.withdraw(home, allowance + 1)
    assert wallet_trial.withdraw(home, 10000) and wallet_trial.redeposit(home, 2500)
    after = wallet_trial.summary()
    assert after["cash_kopecks"][0] == prior["cash_kopecks"][0] - 7500
    assert after["profit_kopecks"] == prior["profit_kopecks"]
    runs["wallet_fixture"] = {"withdrawn_kopecks": 10000, "redeposited_kopecks": 2500,
                              "wallet_balance_kopecks": wallet_trial.owner, "profit_unchanged": True}
    assert len(runs["baseline"]["milestones"]) == 2
    assert runs["baseline"]["profit_kopecks"] > runs["double_prices"]["profit_kopecks"]
    assert runs["no_reorders"]["metrics"]["sold"] == sum(p["openingStock"] for p in ITEMS.values())
    # The person is absent: no voluntary upgrade, withdrawal or recovery work.
    absent, online = World(grow=False), World(grow=False)
    runs["offline_12h"] = catch_up(absent, 12 * 3600)
    for _ in range(6 * DAY // 17):
        online.advance(17)
    online.advance(6 * DAY % 17)
    assert absent.summary() == online.summary()
    assert [s.entries for s in absent.sites] == [s.entries for s in online.sites]
    runs["offline_12h"]["same_as_six_active_days_without_manual_actions"] = True
    runs["offline_12h"]["ledger_rows"] = absent.summary()["ledger_rows"]
    runs["paused_12h"] = catch_up(World(), 12 * 3600, paused=True)
    rollback = World()
    previous = rollback.summary()
    runs["clock_rollback"] = catch_up(rollback, -60)
    assert rollback.summary() == previous
    assert all(v == 0 for v in runs["clock_rollback"].values())
    # Recovery fixture: recognised operating expense, constrained cash, explicit external contribution.
    broke = Site("recovery", "kiosk")
    broke.unlock(0)
    broke.post(0, "opening_cash", cash=1000)
    broke.close(DAY, True)
    assert broke.paused and broke.cash == 0 and broke.debt == 21000
    assert broke.try_work(DAY) and not broke.try_work(DAY + 1)
    broke.due(DAY + CFG["recovery"]["workMinutes"])
    assert broke.debt == 0 and broke.cash == 39000
    broke.paused, broke.active_today = False, True
    assert broke.order(DAY + 60, "bread", 5) == 5
    broke.due(DAY + 90)
    broke.check()
    runs["recovery_fixture"] = {"arrears_before_work_kopecks": 21000, "arrears_after_work_kopecks": broke.debt,
                                "cash_after_five_loaves_kopecks": broke.cash, "bread_units": broke.stock["bread"]}
    specimen = Site("reset", "kiosk")
    specimen.unlock(0)
    specimen.post(0, "opening_cash", cash=CFG["startCash"])
    specimen.observed["bread"] = 46
    specimen.close(DAY, True)
    assert specimen.forecast["bread"] == 3100
    previous_entries = list(specimen.entries)
    specimen.reset(DAY + 60)
    assert previous_entries == specimen.entries and specimen.forecast["bread"] == 2600
    specimen.observed["bread"] = 100
    specimen.close(2 * DAY, True)
    assert specimen.forecast["bread"] == 2600 and specimen.sample_count["bread"] == 0
    specimen.observed["bread"] = 30
    specimen.close(3 * DAY, True)
    assert specimen.forecast["bread"] == 2700 and specimen.sample_count["bread"] == 1
    runs["forecast_fixture"] = {"prior_units": 26, "requested_units": 46, "next_units": 31,
                                "after_reset_units": 26, "partial_day_skipped": True, "after_first_full_day_units": 27, "first_eligible_zero_based_day_after_reset": specimen.eligible["bread"]}
    demo = World()
    demo.advance(5 * DAY)
    assert len(demo.sites) == 2
    before = demo.summary()
    demo.grow = False
    demo.advance(30 * DAY)
    after = demo.summary()
    runs["network_demo_30_days"] = {"additional_ledger_rows": after["ledger_rows"] - before["ledger_rows"],
                                    "additional_units_sold": after["metrics"]["sold"] - before["metrics"]["sold"]}
    milestones = []
    for seed in (17, 71, 177, 4815, 9011, 201, 1493, 185, 4135, 994, 1402, 6127):
        trial = World(seed=seed)
        trial.advance(10 * DAY)
        summary = trial.summary()
        events = {e["event"]: e["completed_days"] for e in trial.events}
        milestones.append({"seed": seed, "shop_after_days": events.get("shop"),
                           "network_after_days": events.get("network"),
                           "final_cash_kopecks": sum(summary["cash_kopecks"])})
    failures = [r["seed"] for r in milestones if r["network_after_days"] is None]
    def spread(column):
        xs = [row[column] for row in milestones if row[column] is not None]
        return {"min": min(xs), "median": median(xs), "max": max(xs)}
    runs["seed_sensitivity"] = {"observations": milestones, "failed_to_reach_network": failures,
                                "shop_day": spread("shop_after_days"), "network_day": spread("network_after_days"),
                                "total_cash_at_day_10_kopecks": spread("final_cash_kopecks")}
    assert not failures
    return {"model": "Design model v1, not C# runtime verification", "seed": SEED, "days_per_strategy": 10, "runs": runs}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true", help="Compare with checked-in reference without overwriting it")
    args = parser.parse_args()
    result = evaluate()
    target = Path(__file__).with_name("economy_results.json")
    if args.check:
        assert result == json.loads(target.read_text(encoding='utf-8')), "reference results differ"
        print("OK: reproducible balance, paired transfers, demand conservation, stock/cash/debt, cap, recovery, reset")
    else:
        target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
        print(target)
