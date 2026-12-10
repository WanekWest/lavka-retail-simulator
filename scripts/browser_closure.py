#!/usr/bin/env python3
"""Targeted browser acceptance on a published local server and disposable test data."""

import argparse
import json
import re
import sqlite3
import sys
import time
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import expect, sync_playwright

from browser_published import PublishedAcceptance


class Closure(PublishedAcceptance):
    def __init__(self, context, base, output, database):
        super().__init__(context, base, output)
        self.database = database
        self.context.unroute(self.hub, self.deny_hub)

    def load(self, page=None, path=''):
        page = page or self.page
        page.set_default_timeout(8000)
        assert page.goto(f'{self.base}/{path}').ok
        expect(page.get_by_role('button', name='Пауза', exact=True)).to_be_enabled(timeout=45000)

    def read_sql(self, query):
        with sqlite3.connect(self.database.resolve().as_uri() + '?mode=ro', uri=True) as db:
            return db.execute(query).fetchall()

    def clock(self):
        return json.loads(self.read_sql('SELECT Clock FROM Saves')[0][0])

    def operations(self, **filters):
        return self.api('operations?' + '&'.join(f'{key}={value}' for key, value in filters.items()))['items']

    def rule(self, threshold, coverage=200):
        self.nav('Управление')
        self.page.locator('#automation-product').select_option('bread')
        self.page.get_by_label('Пополнять автоматически').check()
        self.page.locator('#rule-threshold').fill(str(threshold))
        self.page.locator('#rule-coverage').select_option(str(coverage))
        self.button('Сохранить правило').click()
        return self.until('bread automation applied', lambda: rule if (rule := self.product(self.store())['rule'])['enabled'] and rule['coveragePercent'] == coverage else None)

    def details(self, operation, filters):
        self.nav('Учёт')
        form = self.page.locator('.journal-filters')
        for value in filters.values():
            form.locator('select').filter(has=self.page.locator(f'option[value="{value}"]')).select_option(value)
        with self.page.expect_response(lambda r: '/operations?' in r.url and all(parse_qs(urlsplit(r.url).query).get(key) == [value] for key, value in filters.items())) as loaded:
            self.button('Применить').click()
        assert loaded.value.ok, loaded.value.text()
        pairs = [(index, item) for index, item in enumerate(loaded.value.json()['items']) if item['id'] == operation['id']]
        assert len(pairs) == 1, operation
        self.button('Журнал операций').click()
        self.page.locator('.table-scroll tbody tr').nth(pairs[0][0]).get_by_role('button').click()
        panel = self.page.locator('.receipt-panel')
        expect(panel).to_be_visible()
        expect(panel).to_contain_text(f"№ {operation['sequence']}")
        return panel

    def shopper_and_supply(self):
        self.nav('Смена')
        self.button('Скорость ×1').click()
        expect(self.button('Скорость ×1')).to_have_attribute('aria-pressed', 'true')
        queue = self.page.locator('.shopper:not(.shopper-departing)').first
        expect(queue).to_be_visible(timeout=30000)
        queued = self.until('visible shopper in server queue', lambda: self.store()['queue'], timeout=18)[0]
        expect(self.page.locator('.scene-queue-count')).to_contain_text(re.compile(r'[1-6] /'))
        seen = self.until('sale for visible shopper', lambda: self.operations(type='sale', relatedId=queued['id']), timeout=28)
        expect(self.page.locator('.shopper-departing')).to_be_visible(timeout=15000)
        self.shot('closure-shopper-departure')
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        delivery = self.until('manual bread delivery', lambda: [op for op in self.operations(relatedId=self.order_id) if op['type'] == 'delivery'], timeout=40)[0]
        assert delivery['quantityDelta'] == 10 and delivery['cashDelta'] == -32000
        sale = self.until('same SKU, two bread units in one receipt', lambda: [op for op in self.operations(type='sale', productId='bread') if op['quantityDelta'] == -2 and op['gameTimeMilliseconds'] > delivery['gameTimeMilliseconds']], timeout=80)[0]
        view = self.details(sale, {'type': 'sale', 'productId': 'bread'})
        expect(view).to_contain_text('Продажа: Хлеб, 2 шт.')
        expect(view).to_contain_text('Цена за единицу')
        expect(view).to_contain_text('Выручка')
        assert sale['revenueDelta'] == 2 * sale['unitPrice']
        self.shot('closure-bread-two-unit-receipt')
        view = self.details(delivery, {'type': 'delivery', 'productId': 'bread'})
        expect(view).to_contain_text('Хлеб')
        expect(view).to_contain_text('+10 шт.')
        self.button('Связанные операции').click()
        expect(self.page.locator('.table-scroll').get_by_role('button', name='Заказ', exact=True)).to_be_visible()
        expect(self.page.locator('.table-scroll').get_by_role('button', name='Поставка', exact=True)).to_be_visible()
        self.shot('closure-delivery-linked-order')
        assert seen[0]['relatedId'] == queued['id']
        return {'shopperQueueCustomerId': queued['id'], 'matchedSaleId': seen[0]['id'], 'orderedSku': 'bread',
                'manualOrderId': self.order_id, 'delivery': delivery, 'twoUnitReceipt': sale}

    def flow(self):
        self.startup()
        self.order()
        self.rule(22)
        self.check('REQ01/15/18 same SKU, linked operations, visible shopper', self.shopper_and_supply)

    def precise_refusal_and_blocked_rule(self):
        self.load()
        self.nav('Закупки')
        before = self.store()
        assert before['freeCash'] == 10000 and self.product(before)['cost'] == 5000
        units = self.page.get_by_label('Партия, шт.')
        units.fill('3')
        expect(self.page.get_by_text(re.compile('Не хватает денег в кассе: 50,00 ₽'))).to_be_visible()
        expect(self.button('Оформить заказ')).to_be_disabled()
        assert self.store() == before
        self.shot('closure-exact-50-ruble-deficit')
        units.fill('2')
        expect(self.button('Оформить заказ')).to_be_enabled()
        self.button('Оформить заказ').click()
        self.until('all cash reserved', lambda: self.store()['freeCash'] == 0)
        self.rule(30)
        self.button('Скорость ×4').click()
        blocked = self.until('rule explicitly blocked by budget while manual order in transit', lambda: [d for d in self.api('rule-decisions?storeId=home&productId=bread')['items'] if d['orderedQuantity'] == 0 and d['incoming'] > 0 and d['budgetLimit'] == 0], timeout=20)[0]
        self.button('Пауза').click()
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        panel = self.page.locator('.automation-history')
        panel.get_by_role('button', name='Обновить', exact=True).click()
        expect(panel.get_by_text(blocked['reason'], exact=True)).to_be_visible()
        self.shot('closure-rule-budget-block')
        return {'fixture': 'custom economy: cash 10000 kopecks, bread cost 5000, slowed visitors',
                'refusal': {'cash': 10000, 'lotCost': 15000, 'deficit': 5000}, 'blockedRule': blocked}


    def learned_fixture(self):
        self.load()
        self.nav('Управление')
        self.page.locator('#automation-product').select_option('water')
        scope = 'storeId=home&productId=water'
        history = self.api(f'rule-decisions?{scope}')['items']
        previous = next(row for row in history if row['tradingDay'] == 5)
        next_check = next(row for row in reversed(history) if row['tradingDay'] == 6)
        change = next(row for row in self.api(f'forecast-changes?{scope}')['items'] if row['tradingDay'] == 5)
        assert (previous['coveragePercent'], previous['threshold']) == (next_check['coveragePercent'], next_check['threshold'])
        assert (previous['targetStock'], next_check['targetStock']) == (28, 32)
        assert (change['previousHundredths'], change['currentHundredths']) == (previous['forecastHundredths'], next_check['forecastHundredths'])
        assert next_check['forecastVersion'] == change['version']
        assert (3 * change['previousHundredths'] + 100 * change['observedUnits'] + 2) // 4 == change['currentHundredths']
        decisions = self.page.locator('.automation-history .decision-list li')
        expect(decisions.filter(has_text='цель 32')).not_to_have_count(0)
        expect(decisions.filter(has_text='цель 28')).not_to_have_count(0)
        self.shot('closure-learned-rule-target')
        self.button('Обновления прогноза').click()
        expect(self.page.get_by_text(re.compile(f"Запрошено за смену — {change['observedUnits']} шт"))).to_be_visible()
        self.shot('closure-learned-water-forecast')
        self.button('Решения правила').click()
        success = decisions.filter(has=self.page.get_by_role('button', name='Заказ и поставка', exact=True)).first
        expect(success).to_contain_text('Лимит места')
        expect(success).to_contain_text('в пути')
        expect(success).to_contain_text('версия')
        self.shot('closure-successful-rule')
        success.get_by_role('button', name='Заказ и поставка', exact=True).click()
        expect(self.page.locator('.table-scroll').get_by_role('button', name='Заказ', exact=True)).to_be_visible()
        self.shot('closure-rule-linked-order')
        payment = self.operations(type='arrears_payment', storeId='home')[0]
        panel = self.details(payment, {'type': 'arrears_payment', 'storeId': 'home'})
        expect(panel).to_contain_text('Без товара')
        expect(panel).to_contain_text('Движение денег')
        self.shot('closure-money-without-sku')
        return {'fixture': 'shop and branch progression obtained through normal HTTP commands', 'sku': 'water',
                'previousCheck': previous, 'observedChange': change, 'nextCheck': next_check, 'payment': payment}

    def price_conflict(self):
        first = self.page
        first.route(self.hub, self.deny_hub)
        self.load(first)
        self.nav('Товары')
        before = self.api()
        assert self.product(before['stores'][0])['price'] == 5500
        first.locator('#sale-price').fill('57')
        held = []

        def delay_snapshot(route):
            held.append(route)

        first.route('**/api/v1/game', delay_snapshot)
        second = self.context.new_page()
        try:
            self.load(second)
            second.get_by_role('button', name='Товары', exact=True).click()
            second.locator('#sale-price').fill('81')
            with second.expect_response(lambda r: r.url.endswith('/game/commands') and r.request.method == 'POST') as updated:
                second.get_by_role('button', name='Сохранить цену', exact=True).click()
            assert updated.value.ok, updated.value.text()
            assert self.product(self.store())['price'] == 8100
            with first.expect_response(lambda r: r.url.endswith('/game/commands') and r.request.method == 'POST') as stale:
                first.get_by_role('button', name='Сохранить цену', exact=True).click()
            conflict = stale.value
            assert conflict.status == 409 and conflict.json()['code'] == 'command_version', conflict.text()
            assert conflict.request.post_data_json['expectedCommandVersion'] == before['commandVersion']
            assert conflict.request.post_data_json['price'] == 5700
        finally:
            first.unroute('**/api/v1/game', delay_snapshot)
            for request in held:
                request.continue_()
        expect(first.locator('.order-form .field-error').filter(has_text='Другая команда уже выполнена.')).to_be_visible()
        expect(first.get_by_text('Черновик относится к предыдущей версии. Сохранённая цена сейчас — 81 ₽.')).to_be_visible(timeout=15000)
        expect(first.get_by_role('button', name='Сохранить цену', exact=True)).to_be_disabled()
        self.shot('closure-price-conflict')
        first.get_by_role('button', name='Загрузить текущую цену', exact=True).click()
        expect(first.locator('#sale-price')).to_have_value('81')
        expect(second.locator('#sale-price')).to_have_value('81')
        assert self.product(self.store())['price'] == 8100
        return {'sku': 'bread', 'oldPriceKopecks': 5500, 'staleProposedKopecks': 5700, 'committedPriceKopecks': 8100,
                'staleHttpStatus': conflict.status, 'errorCode': conflict.json()['code'],
                'staleCommandVersion': before['commandVersion'], 'newCommandVersion': updated.value.json()['commandVersion'],
                'bothEditorsAfterReloadKopecks': 8100, 'heldFirstTabReads': len(held)}

    def large_journal(self):
        run = next(scenario for scenario in self.api('scenarios') if scenario['days'] == 60 and scenario['status'] == 'completed')
        self.load(path=f"scenarios/{run['id']}")
        self.button('Журнал операций').click()
        table = self.page.locator('.table-scroll')
        expect(table.locator('tbody tr')).to_have_count(50)
        layouts = {}
        for width in (320, 360, 1440):
            self.page.set_viewport_size({'width': width, 'height': 850})
            page_width = self.page.evaluate('document.documentElement.scrollWidth')
            scroll = table.evaluate('el => ({width: el.clientWidth, full: el.scrollWidth, overflow: getComputedStyle(el).overflowX})')
            assert page_width <= width and scroll['overflow'] in ('auto', 'scroll'), (width, page_width, scroll)
            table.locator('tbody tr').last.scroll_into_view_if_needed()
            expect(self.button('Дальше')).to_be_visible()
            layouts[width] = {'pageWidth': page_width, **scroll}
            if width < 1440:
                self.shot(f'closure-large-journal-{width}')
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        try:
            self.until('SignalR receives notifications while large journal is open', lambda: self.hub_event_times, timeout=15)
            start = time.monotonic()
            self.page.wait_for_timeout(10000)
            stop = time.monotonic()
            events = [stamp for stamp in self.hub_event_times if start <= stamp <= stop]
            peak = max((sum(0 <= event - left < 1 for event in events) for left in events), default=0)
            assert len(events) >= 4 and peak <= 2, (events, peak)
            expect(table.locator('tbody tr')).to_have_count(50)
        finally:
            self.button('Пауза').click()
            expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        self.page.evaluate('''() => {
            const textEls = [...document.querySelectorAll('body *')].filter(el =>
                el.matches('input,select,button') || [...el.childNodes].some(node => node.nodeType === 3 && node.textContent.trim()));
            const sizes = textEls.map(el => [el, parseFloat(getComputedStyle(el).fontSize)]);
            for (const [el, size] of sizes) el.style.setProperty('font-size', `${size * 2}px`, 'important');
        }''')
        enlarged = {'fontSize': self.page.locator('main h1').evaluate('el => getComputedStyle(el).fontSize'),
                    'viewport': self.page.evaluate('innerWidth'), 'pageWidth': self.page.evaluate('document.documentElement.scrollWidth')}
        self.shot('closure-text-only-200')
        expect(self.button('Дальше')).to_be_visible()
        assert enlarged['pageWidth'] <= enlarged['viewport'], enlarged
        return {'rows': run['operationCount'], 'layouts': layouts, 'textOnly200': enlarged,
                'signalrWhileJournalOpen': {'sampleSeconds': round(stop - start, 3), 'messages': len(events), 'maxRolling1000ms': peak}}

    def pause_and_drain(self):
        if self.api()['speed'] != 0:
            self.button('Пауза').click()
            expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        for _ in range(10):
            summary = self.api()['returnSummary']
            if summary is None:
                return
            self.button('Понятно').click()
            self.until('prior return summary acknowledged', lambda: (self.api()['returnSummary'] or {}).get('id') != summary['id'])
        raise AssertionError('Unexpected backlog of return summaries')

    def network_and_copy(self):
        first = self.page
        self.load(first)
        second = self.context.new_page()
        self.load(second)
        self.button('Скорость ×4').click()
        expect(second.get_by_role('button', name='Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        self.until('two live leases', lambda: len(self.clock()['leases']) == 2)
        baseline = self.api()['lastOperationSequence']
        self.context.route(self.api_route, self.deny_api)
        try:
            for page in (first, second):
                expect(page.get_by_text('Связь с лавкой потеряна', exact=True)).to_be_visible(timeout=16000)
                expect(page.get_by_role('button', name='Пауза', exact=True)).to_be_disabled()
                expect(page.get_by_role('heading', name='Торговая смена')).to_be_visible()
            self.until('server commits gameplay while both tabs disconnected', lambda: self.api()['lastOperationSequence'] > baseline, timeout=30)
            self.shot('closure-two-tabs-api-off')
        finally:
            self.context.unroute(self.api_route, self.deny_api)
        for page in (first, second):
            expect(page.get_by_role('button', name='Пауза', exact=True)).to_be_enabled(timeout=20000)
        self.pause_and_drain()
        expect(second.get_by_role('button', name='Пауза', exact=True)).to_have_attribute('aria-pressed', 'true')
        self.until('fixed visible clocks converge', lambda: first.locator('.clock-reading').inner_text() == second.locator('.clock-reading').inner_text())
        self.check('REQ31 two browser snapshots recover together', lambda: {'clock': first.locator('.clock-reading').inner_text(),
                   'operationsDuringOutage': self.api()['lastOperationSequence'] - baseline, 'blockedApiRequests': len(self.blocked_api)})
        second.close(run_before_unload=True)
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        first.close(run_before_unload=True)
        time.sleep(18)
        after_absence = self.context.new_page()
        self.page = after_absence
        dropped = []

        def lose_summary(route):
            if dropped:
                route.continue_()
                return
            reply = route.fetch()
            current = reply.json() if reply.ok else {}
            summary = current.get('returnSummary')
            if not dropped and summary is not None and summary['advancedGameMilliseconds'] > 0:
                fence = int(current['lastOperationSequence'])
                rows = self.read_sql(f"SELECT Seq, Json FROM History WHERE Scope='00000000-0000-0000-0000-000000000000' AND Stream='op' AND Seq <= {fence} ORDER BY Seq")
                dropped.append((summary, fence, rows))
                route.abort('connectionreset')
            else:
                route.fulfill(response=reply)

        after_absence.route('**/api/v1/game', lose_summary)
        self.load()
        expect(self.page.get_by_role('heading', name='Итоги отсутствия')).to_be_visible(timeout=20000)
        assert len(dropped) == 1, dropped
        summary, fence, persisted_before_retry = dropped[0]
        retry = self.api()['returnSummary']
        assert retry == summary and summary['advancedGameMilliseconds'] == summary['creditedWallMilliseconds'] * 72
        before = self.read_sql(f"SELECT Seq, Json FROM History WHERE Scope='00000000-0000-0000-0000-000000000000' AND Stream='op' AND Seq <= {int(fence)} ORDER BY Seq")
        assert summary == self.api()['returnSummary']
        assert before == persisted_before_retry
        assert before == self.read_sql(f"SELECT Seq, Json FROM History WHERE Scope='00000000-0000-0000-0000-000000000000' AND Stream='op' AND Seq <= {int(fence)} ORDER BY Seq")
        related = [(row['type'],row['relatedId']) for _, raw in before if (row := json.loads(raw))['type'] in ('sale','delivery')]
        assert len(related) == len(set(related)), related
        after_absence.unroute('**/api/v1/game', lose_summary)
        self.shot('closure-return-response-retry')
        self.pause_and_drain()
        self.check('REQ27 committed absence reply lost and retried', lambda: {'summaryId': summary['id'], 'creditedWallMs': summary['creditedWallMilliseconds'],
                   'gameAdvanceMs': summary['advancedGameMilliseconds'], 'summaryOperationFence': fence, 'stableLedgerRows': len(before),
                   'postedDuringAbsence': summary['lastOperationSequence'] - summary['firstOperationSequence'] + 1 if summary['firstOperationSequence'] else 0})
        original = self.api()
        created = self.scenario(7)
        self.button('Повторить из этого снимка').click()
        expect(self.page.locator('#scenario-progress-title')).to_have_text('Готово', timeout=30000)
        expected_run = self.until('repeat scenario created', lambda: [r for r in self.api('scenarios') if r['days'] == 7 and r['id'] != created['id'] and r['status'] == 'completed'], timeout=30)[0]
        assert expected_run['seed'] == created['seed'] and expected_run['operationCount'] == created['operationCount']
        self.page.get_by_role('link', name='Вернуться в игру', exact=True).click()
        expect(self.page.get_by_role('heading', name='Торговая смена')).to_be_visible(timeout=20000)
        returned = self.api()
        assert all(original[key] == returned[key] for key in ('epoch', 'saveId', 'gameTimeMilliseconds', 'lastOperationSequence', 'speed'))
        self.pause_and_drain()
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        self.page.close(run_before_unload=True)
        time.sleep(8)
        self.page = self.context.new_page()
        self.load()
        expect(self.page.get_by_role('heading', name='Итоги отсутствия')).to_be_visible(timeout=20000)
        after_copy = self.api()['returnSummary']
        assert 0 < after_copy['creditedWallMilliseconds'] <= 3600000
        assert after_copy['advancedGameMilliseconds'] == after_copy['creditedWallMilliseconds'] * 72
        self.pause_and_drain()
        self.check('REQ40 copy repeated and returned to same world', lambda: {'originalWorld': original['saveId'],
                   'scenarioIds': [created['id'],expected_run['id']], 'seed': created['seed'], 'operationsPerCopy': created['operationCount'],
                   'mainSequenceBeforeCopy': original['lastOperationSequence'], 'mainSequenceAfterCopy': returned['lastOperationSequence'],
                   'beforeCopy': {'creditedWallMs': summary['creditedWallMilliseconds'], 'gameMs': summary['advancedGameMilliseconds']},
                   'afterCopy': {'creditedWallMs': after_copy['creditedWallMilliseconds'], 'gameMs': after_copy['advancedGameMilliseconds']}})
        return {'completedChildChecks': 3}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--url', required=True)
    parser.add_argument('--chromium', type=Path, required=True)
    parser.add_argument('--database', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--case', choices=('flow', 'cash', 'journal', 'network', 'learned-fixture', 'price-conflict'), required=True)
    parser.add_argument('--disposable-save', action='store_true', required=True)
    args = parser.parse_args()
    target = urlsplit(args.url)
    if target.scheme != 'http' or target.hostname not in {'127.0.0.1', 'localhost', '::1'} or target.username or target.path not in ('', '/'):
        parser.error('Use the root URL of the isolated local HTTP server')
    args.output.mkdir(parents=True, exist_ok=False)
    with sync_playwright() as playwright:
        with playwright.chromium.launch(executable_path=args.chromium.resolve(), headless=True) as browser:
            with browser.new_context(viewport={'width': 1440, 'height': 900}, locale='ru-RU') as context:
                test = Closure(context, args.url, args.output, args.database)
                if args.case == 'flow':
                    test.flow()
                elif args.case == 'cash':
                    test.check('REQ10/12 exact deficit and rule budget block', test.precise_refusal_and_blocked_rule)
                elif args.case == 'learned-fixture':
                    test.check('REQ07/08/12/15 linked successful rule, changed rounded target, payment', test.learned_fixture)
                elif args.case == 'price-conflict':
                    test.check('REQ38 stale price conflict and fresh visible price', test.price_conflict)
                elif args.case == 'journal':
                    test.check('REQ19/37 narrow large journal and SignalR rate', test.large_journal)
                else:
                    test.check('REQ27/31/40 lost summary, API outage, copy return', test.network_and_copy)
                return int(any(check['status'] != 'passed' for check in test.results))


if __name__ == '__main__':
    sys.exit(main())
