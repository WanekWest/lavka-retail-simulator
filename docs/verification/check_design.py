"""Additional acceptance checks for design artifacts, not the future C# application."""
import importlib.util
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
spec = importlib.util.spec_from_file_location('economy_model', ROOT / 'verification/economy_model.py')
model = importlib.util.module_from_spec(spec)
import sys
sys.modules[spec.name] = model
spec.loader.exec_module(model)

def run():
    expected = json.loads((ROOT / 'verification/economy_results.json').read_text(encoding='utf-8'))
    actual = model.evaluate()
    assert actual == expected, 'The reference economy results are not reproducible'
    cfg = json.loads((ROOT / 'config/economy.json').read_text(encoding='utf-8'))
    assert len(cfg['products']) == 10
    assert len({x['id'] for x in cfg['products']}) == 10
    assert sum(x['openingStock'] for x in cfg['products']) == 38
    assert sum(x['openingStock'] * x['cost'] for x in cfg['products']) == 132000
    assert cfg['clock']['wallSecondsPerDayAt1x'] == 600
    assert cfg['clock']['offlineCapWallSeconds'] == 3600

    # Compare a controlled observation with learning disabled/enabled.
    # Both variants have identical cash, inventory and incoming orders before ordering.
    def next_bread_order(learning):
        site = model.Site('adaptation-check', 'kiosk')
        site.unlock(0)
        site.post(0, 'opening_cash', cash=1000000)
        for product in cfg['products']:
            if product['stage'] == 'kiosk':
                site.observed[product['id']] = product['prior']
        site.observed['bread'] = 46
        site.close(model.DAY, learning)
        before = list(site.entries)
        site.run(model.DAY, model.SEED, 100, True)
        quantity = sum(q for _, product, q in site.orders if product == 'bread')
        # Placing an order creates a reservation, not a payment or inventory receipt.
        assert site.entries == before
        return quantity, site.forecast['bread']
    fixed, fixed_forecast = next_bread_order(False)
    adaptive, adaptive_forecast = next_bread_order(True)
    assert (fixed, adaptive, fixed_forecast, adaptive_forecast) == (26, 31, 2600, 3100)

    # A larger design run resolves the proposed 10,000-ledger-row volume target.
    # This is not a database or UI performance benchmark.
    world = model.World()
    world.advance(5 * model.DAY)
    assert len(world.sites) == 2
    before = world.summary()
    world.grow = False
    world.advance(60 * model.DAY)
    after = world.summary()
    rows = after['ledger_rows'] - before['ledger_rows']
    assert rows >= 10000
    assert not any(after['arrears_kopecks'])

    acceptance = (ROOT / 'design/06_ACCEPTANCE.md').read_text(encoding='utf-8')
    ids = re.findall(r'^\|\s*(REQ-\d+)\s*\|', acceptance, re.M)
    assert len(ids) == len(set(ids)) == 40, ids
    result = {
        'scope': 'Design artifacts and preliminary Python economic model only',
        'economy_reference_reproduced': True,
        'catalog_items': 10,
        'opening_stock_units': 38,
        'opening_stock_cost_kopecks': 132000,
        'adaptation_changes_next_order': {
            'observed_bread_units': 46,
            'unadapted_order_units': fixed,
            'adapted_order_units': adaptive,
            'cash_ledger_unchanged_until_delivery': True
        },
        'network_60_days': {
            'additional_ledger_rows': rows,
            'additional_sold_units': after['metrics']['sold'] - before['metrics']['sold'],
            'financial_and_inventory_invariants_passed': True,
            'database_or_ui_performance_test': False
        },
        'unique_planned_acceptance_scenarios': 40,
        'csharp_application_tested': False
    }
    (ROOT / 'verification/design_checks.json').write_text(json.dumps(result, ensure_ascii=False, indent=2)+'\n', encoding='utf-8')
    print(json.dumps(result, ensure_ascii=False, indent=2))

if __name__ == '__main__':
    run()
