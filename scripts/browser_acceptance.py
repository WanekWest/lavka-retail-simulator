#!/usr/bin/env python3
"""Drive the live Lavka WASM client against a disposable local C# server."""

import argparse
import json
import re
import sys
import time
from pathlib import Path
from urllib.parse import urlsplit

from playwright.sync_api import expect, sync_playwright


class Acceptance:
    def __init__(self, context, base, output):
        self.context = context
        self.page = context.new_page()
        self.page.set_default_timeout(7000)
        self.base = base.rstrip('/')
        self.output = output
        self.results = []
        self.remote = set()
        self.page_errors = []
        self.page.on('request', self.observe_request)
        self.page.on('pageerror', lambda error: self.page_errors.append(str(error)))

    def observe_request(self, request):
        if request.url.startswith(('http://', 'https://')) and urlsplit(request.url).netloc != urlsplit(self.base).netloc:
            self.remote.add(request.url)

    def api(self, path='game'):
        response = self.context.request.get(f'{self.base}/api/v1/{path}', timeout=12000)
        assert response.ok, f'GET {path}: {response.status} {response.text()[:500]}'
        return response.json()

    def until(self, description, predicate, timeout=12):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if observed := predicate():
                return observed
            self.page.wait_for_timeout(300)
        raise AssertionError(f'Timed out after {timeout}s: {description}')

    def store(self):
        return self.api()['stores'][0]

    @staticmethod
    def product(store, product_id='bread'):
        return next(product for product in store['products'] if product['id'] == product_id)

    def button(self, name):
        return self.page.get_by_role('button', name=name, exact=True)

    def nav(self, name):
        nav = self.page.get_by_role('navigation', name='Разделы лавки')
        button = nav.get_by_role('button', name=name, exact=True, include_hidden=True)
        if not button.is_visible():
            nav.get_by_role('button', name='Ещё', exact=True).click()
        button.click()
        expect(button).to_have_attribute('aria-current', 'page')

    def shot(self, name):
        self.page.screenshot(path=self.output / f'{name}.png', full_page=True, animations='disabled')

    def write(self):
        (self.output / 'BROWSER_RESULTS.json').write_text(json.dumps({
            'baseUrl': self.base, 'browser': self.context.browser.version,
            'checks': self.results, 'externalRequests': sorted(self.remote), 'pageErrors': self.page_errors,
        }, ensure_ascii=False, indent=2) + '\n')

    def check(self, label, method):
        start = time.monotonic()
        print(label, flush=True)
        result = {'check': label}
        try:
            result['observed'] = method()
            result['status'] = 'passed'
        except Exception as error:
            result.update(status='failed', error=str(error))
            try:
                self.shot(f'failure-{len(self.results) + 1:02}')
            except Exception:
                pass
        finally:
            result['durationSeconds'] = round(time.monotonic() - start, 2)
            self.results.append(result)
            self.write()
        print(f"  {result['status']}: {result.get('observed', result.get('error'))}", flush=True)
        return result['status'] == 'passed'

    def startup(self):
        assert self.page.goto(self.base).ok
        expect(self.page.get_by_role('heading', name='Торговая смена')).to_be_visible(timeout=60000)
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true', timeout=60000)
        state = self.api()
        store = state['stores'][0]
        assert (state['tradingDay'], state['clock'], state['speed']) == (1, '08:00', 0), state
        assert (store['cash'], store['reserved']) == (220000, 0), store
        products = [p for p in store['products'] if p['unlocked']]
        assert len(products) == 5 and sum(p['stock'] for p in products) == 38
        expect(self.page.get_by_text(re.compile(r'2[\s\u00a0]200\s*₽')).first).to_be_visible()
        assert not self.remote, self.remote
        self.shot('01-shift-desktop')
        return {'cash': store['cash'], 'stock': sum(p['stock'] for p in products), 'unlocked': len(products)}

    def order(self):
        self.nav('Закупки')
        self.page.get_by_label('Товар для закупки').select_option('bread')
        units = self.page.get_by_label('Партия, шт.')
        before = self.store()
        units.fill('99999')
        expect(self.page.get_by_text(re.compile(r'Доступно \d+ шт\.'))).to_be_visible()
        expect(self.button('Оформить заказ')).to_be_disabled()
        self.shot('02-order-refusal')
        assert self.store()['orders'] == before['orders'] and self.store()['cash'] == before['cash']
        units.fill('1.5')
        expect(self.button('Оформить заказ')).to_be_disabled()
        units.fill('10')
        expect(self.page.get_by_text('Резерв после заказа')).to_be_visible()
        with self.page.expect_response(lambda r: '/game/commands' in r.url and r.request.method == 'POST') as placed:
            self.button('Оформить заказ').click()
        assert placed.value.ok, placed.value.text()
        store = self.store()
        product = self.product(store)
        assert (store['cash'], store['reserved'], product['stock'], product['incoming']) == (220000, 32000, 10, 10)
        self.order_id = store['orders'][0]['id']
        expect(self.button('Операции заказа')).to_be_visible()
        self.shot('03-order-in-transit')
        return {'orderId': self.order_id, 'reserved': store['reserved'], 'cash': store['cash']}

    def retry(self):
        self.nav('Закупки')
        self.page.get_by_label('Товар для закупки').select_option('bread')
        self.page.get_by_label('Партия, шт.').fill('2')
        expect(self.page.get_by_text('Резерв после заказа')).to_be_visible()
        url = '**/api/v1/game/commands'
        deliveries = []

        def disconnect_after_commit(route):
            response = route.fetch()
            deliveries.append((route.request.post_data_json, response.status, response.json()))
            route.abort('connectionreset')

        before = len(self.store()['orders'])
        self.page.route(url, disconnect_after_commit, times=1)
        try:
            self.button('Оформить заказ').click()
            expect(self.button('Повторить отправку')).to_be_visible()
        finally:
            self.page.unroute(url, disconnect_after_commit)
        assert deliveries and deliveries[0][1] == 200, deliveries
        assert len(self.store()['orders']) == before + 1
        with self.page.expect_response(lambda r: '/game/commands' in r.url and r.request.method == 'POST') as retried:
            self.button('Повторить отправку').click()
        assert retried.value.ok, retried.value.text()
        assert retried.value.request.post_data_json == deliveries[0][0]
        assert retried.value.json() == deliveries[0][2]
        assert len(self.store()['orders']) == before + 1
        return {'requestId': deliveries[0][0]['commandId'], 'ordersAdded': 1}

    def sale_and_automation(self):
        self.nav('Товары')
        self.page.get_by_role('row').filter(has_text='Хлеб').get_by_role('button').click()
        expect(self.page.get_by_role('heading', name='Цена продажи')).to_be_visible()
        price = self.page.locator('#sale-price')
        before = self.product(self.store())['price']
        price.fill('0')
        self.button('Сохранить цену').click()
        expect(self.page.locator('.price-form .field-error, .order-form .field-error').first).to_be_visible()
        assert self.product(self.store())['price'] == before
        price.fill(str((before + 100) // 100))
        self.button('Сохранить цену').click()
        updated = self.until('updated bread price', lambda: self.product(self.store())['price'] == before + 100)
        self.nav('Управление')
        self.page.locator('#automation-product').select_option('bread')
        self.page.get_by_label('Пополнять автоматически').check()
        self.page.locator('#rule-threshold').fill('20')
        self.button('Сохранить правило').click()
        self.until('bread rule saved', lambda: self.product(self.store())['rule']['enabled'])
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        self.until('bread rule decision', lambda: self.api('rule-decisions?storeId=home&productId=bread')['items'], timeout=25)
        self.until('delivery and sale', lambda: self.api('operations?type=delivery&productId=bread')['items'] and self.api('operations?type=sale')['items'], timeout=90)
        delivered = self.api(f'operations?relatedId={self.order_id}')['items']
        assert any(x['type'] == 'delivery' and x['quantityDelta'] == 10 and x['cashDelta'] == -32000 for x in delivered), delivered
        self.nav('Смена')
        self.button('Последний чек').click()
        expect(self.page.locator('#receipt-title')).to_be_visible()
        self.shot('04-sale-receipt')
        self.button('Закрыть').click()
        self.until('second trading day', lambda: self.api()['tradingDay'] >= 2, timeout=175)
        self.button('Пауза').click()
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        fees = self.api('operations?storeId=home&type=operating_expense&fromDay=1&toDay=1')['items']
        assert len(fees) == 1 and fees[0]['tradingDay'] == 1 and fees[0]['profitDelta'] == -22000, fees
        self.nav('Управление')
        forecast = self.product(self.store())['forecast']
        assert forecast['fullDaysUsed'] >= 1 and forecast['lastObservedUnits'] is not None, forecast
        assert forecast['currentHundredths'] == (3 * forecast['previousHundredths'] + 100 * forecast['lastObservedUnits'] + 2) // 4
        self.button('Обновления прогноза').click()
        self.shot('05-automation-and-learning')
        self.button('Сбросить адаптацию').click()
        self.button('Подтвердить сброс').click()
        result = self.until('forecast reset', lambda: current if (current := self.product(self.store())['forecast'])['version'] > forecast['version'] else None)
        assert result['currentHundredths'] == result['baselineHundredths'] and result['fullDaysUsed'] == 0
        return {'priceChanged': updated, 'fullDayForecast': forecast, 'resetForecast': result}

    def queued_price(self):
        self.button('Скорость ×1').click()
        self.until('nonempty queue', lambda: self.store()['queue'], timeout=50)
        self.button('Пауза').click()
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        store = self.store()
        assert store['queue'], 'Queue completed before pause was accepted'
        customer = store['queue'][0]
        product = self.product(store, customer['productId'])
        assert customer['quotedPrice'] == product['price']
        self.nav('Товары')
        self.page.get_by_role('button', name=product['name'], exact=True).click()
        replacement = product['price'] + 100
        self.page.locator('#sale-price').fill(str(replacement // 100))
        self.button('Сохранить цену').click()
        self.until('new catalog price', lambda: self.product(self.store(), product['id'])['price'] == replacement)
        current = self.store()['queue'][0]
        assert current['id'] == customer['id'] and current['quotedPrice'] == customer['quotedPrice'], current
        self.nav('Смена')
        self.shot('15-queue-after-price-change')
        self.button('Скорость ×4').click()
        old_sales = self.until('sale for already queued customer', lambda: self.api(f"operations?type=sale&relatedId={customer['id']}")['items'], timeout=35)
        assert len(old_sales) == 1 and old_sales[0]['unitPrice'] == customer['quotedPrice'], old_sales
        new_sales = self.until('new customer sale at new price', lambda: [op for op in self.api(f"operations?type=sale&productId={product['id']}")['items'] if op['unitPrice'] == replacement], timeout=140)
        self.button('Пауза').click()
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        return {'product': product['id'], 'previousSale': old_sales[0], 'newSale': new_sales[0]}

    def journal(self):
        self.nav('Учёт')
        panel = self.page.locator('.journal-filters')
        panel.get_by_label('Тип операции').select_option('sale')
        panel.locator('select').filter(has=self.page.locator('option[value="bread"]')).select_option('bread')
        panel.get_by_label('С дня').fill('1')
        panel.get_by_label('По день').fill('1')
        with self.page.expect_response(lambda r: '/operations?' in r.url and 'type=sale' in r.url) as loaded:
            self.button('Применить').click()
        assert loaded.value.ok, loaded.value.text()
        listing = loaded.value.json()
        assert listing['totalCount'] > 0 and len(listing['items']) <= 50
        assert all((x['tradingDay'], x['productId'], x['type']) == (1, 'bread', 'sale') for x in listing['items'])
        self.button('Журнал операций').click()
        expect(self.page.locator('.journal-metrics dd').first).to_have_text(str(listing['totalCount']))
        self.shot('06-filtered-journal')
        self.button('Отчёт и сверка').click()
        expect(self.page.get_by_role('heading', name='Сверка периода')).to_be_visible()
        self.shot('07-report')
        self.button('Журнал операций').click()
        expect(self.page.locator('.journal-metrics dd').first).to_have_text(str(listing['totalCount']))
        return {'rows': listing['totalCount'], 'slice': listing['viewId']}

    def finance_and_progress(self):
        self.nav('Кошелёк')
        expect(self.page.get_by_role('heading', name='Кошелёк и кассы')).to_be_visible()
        before = self.api()
        self.page.locator('#money-amount').fill('999999')
        self.button('Проверить сумму').click()
        expect(self.page.get_by_role('heading', name='Расчёт денежной операции')).to_be_visible()
        assert self.api()['wallet'] == before['wallet'] and self.store()['cash'] == before['stores'][0]['cash']
        self.shot('08-finance')
        zero = before['wallet']['balance']
        round_trip = None
        if before['stores'][0]['financeLimits']['maximumWithdrawal'] >= 100:
            self.button('Отмена').click()
            self.page.locator('#money-amount').fill('1')
            self.button('Проверить сумму').click()
            self.button('Подтвердить').click()
            self.until('wallet withdrawal balance', lambda: self.api()['wallet']['balance'] == zero + 100)
            assert self.store()['cash'] == before['stores'][0]['cash'] - 100
            self.page.locator('#money-kind').select_option('redeposit')
            self.page.locator('#money-amount').fill('1')
            self.button('Проверить сумму').click()
            self.button('Подтвердить').click()
            self.until('wallet after redeposit', lambda: self.api()['wallet']['balance'] == zero)
            assert self.store()['cash'] == before['stores'][0]['cash']
            assert self.store()['profit'] == before['stores'][0]['profit']
            round_trip = {'withdrawal': 100, 'redeposit': 100, 'cashAfter': self.store()['cash'], 'walletAfter': self.api()['wallet']}
        self.nav('Развитие')
        expect(self.page.get_by_role('heading', name='Развитие')).to_be_visible()
        buttons = self.page.get_by_role('button', name='Продолжить', exact=True)
        expect(buttons).to_have_count(len(before['progression']))
        for button, option in zip(buttons.all(), before['progression']):
            assert button.is_enabled() == option['canExecute'], option
        self.shot('09-progression')
        return {'wallet': before['wallet'], 'roundTrip': round_trip, 'options': before['progression']}

    def saves(self):
        self.nav('Сохранения')
        before = self.api()
        with self.page.expect_response(lambda r: r.url.endswith('/backups') and r.request.method == 'POST') as saved:
            self.button('Создать резервную копию').click()
        assert saved.value.ok, saved.value.text()
        backup = saved.value.json()
        self.page.locator('#new-game-seed').fill(str(before['seed'] + 1))
        self.button('Начать новую игру').click()
        self.button('Создать и открыть').click()
        new = self.until('new save epoch', lambda: state if (state := self.api())['epoch'] != before['epoch'] else None)
        assert new['seed'] == before['seed'] + 1 and len(self.api('backups')) >= 2
        self.nav('Сохранения')
        target = self.page.locator('.decision-list li').filter(has_text=f"сид {backup['seed']}")
        # The new game also saved the previous world, at the same paused game time.
        target.get_by_role('button', name='Восстановить эту копию').last.click()
        self.button('Восстановить').click()
        restored = self.until('restored epoch', lambda: state if (state := self.api())['epoch'] not in (before['epoch'], new['epoch']) else None)
        for key in ('seed', 'economyHash', 'gameTimeMilliseconds', 'wallet', 'stores'):
            assert restored[key] == before[key], f'Changed across backup/restore: {key}'
        self.nav('Сохранения')
        self.shot('10-backups')
        return {'backupId': backup['id'], 'oldEpoch': before['epoch'], 'newEpoch': new['epoch'], 'restoredEpoch': restored['epoch']}

    def scenario(self, days):
        before = self.api()
        assert self.page.goto(f'{self.base}/scenarios').ok
        expect(self.page.get_by_role('heading', name='Создать учебную копию')).to_be_visible(timeout=25000)
        self.page.get_by_label('Игровые дни').select_option(str(days))
        with self.page.expect_response(lambda r: r.url.endswith('/scenarios') and r.request.method == 'POST') as started:
            self.button('Начать расчёт').click()
        assert started.value.ok, started.value.text()
        run = started.value.json()
        expect(self.page.locator('#scenario-source-title')).to_be_visible()
        if days == 60:
            self.button('Пауза расчёта').click()
            expect(self.button('Продолжить расчёт')).to_be_visible()
            paused = self.api(f"scenarios/{run['id']}")
            assert paused['status'] == 'paused'
            self.shot('11-scenario-paused')
            self.button('Продолжить расчёт').click()
        expect(self.page.locator('#scenario-progress-title')).to_have_text('Готово', timeout=180000)
        ended = self.api(f"scenarios/{run['id']}")
        assert (ended['days'], ended['status'], ended['percent'], ended['source']) == (days, 'completed', 100, 'prepared-network')
        assert ended['operationCount'] >= (10000 if days == 60 else 1), ended
        expect(self.page.get_by_role('progressbar', name='Готовность сценария')).to_have_attribute('value', '100')
        assert self.api()['lastOperationSequence'] == before['lastOperationSequence']
        result = {name: ended[name] for name in ('id', 'days', 'source', 'seed', 'operationCount', 'elapsedMilliseconds')}
        if days == 60:
            result['journal'] = self.scenario_journal(run['id'])
        return result

    def scenario_journal(self, scenario_id):
        page = self.page
        route = f'/scenarios/{scenario_id}'
        if not page.url.endswith(route):
            assert page.goto(f'{self.base}{route}').ok
        expect(page.locator('#scenario-progress-title')).to_have_text('Готово', timeout=25000)
        self.button('Журнал операций').click()
        refresh = page.locator('.journal-filters').get_by_role('button', name=re.compile(r'^(Обновить срез|Показать новые операции)$'))
        start = time.monotonic()
        operations_path = f'/scenarios/{scenario_id}/operations'
        with page.expect_response(lambda r: operations_path in r.url) as first_loaded:
            refresh.click()
        first = first_loaded.value
        assert first.ok, first.text()
        listing = first.json()
        latency = round(1000 * (time.monotonic() - start), 1)
        table = page.locator('.table-scroll')
        expect(table.locator('tbody tr')).to_have_count(len(listing['items']))
        assert len(listing['items']) == 50 and listing['nextBeforeSequence'], listing['totalCount']
        table.locator('tbody tr').last.scroll_into_view_if_needed()
        self.shot('12-scenario-complete')
        with page.expect_response(lambda r: operations_path in r.url and 'before=' in r.url) as next_loaded:
            self.button('Дальше').click()
        assert next_loaded.value.ok, next_loaded.value.text()
        following = next_loaded.value.json()
        expect(page.get_by_text('Страница 2', exact=True)).to_be_visible()
        assert following['viewId'] == listing['viewId'] and following['snapshotSequence'] == listing['snapshotSequence']
        assert not set(row['sequence'] for row in listing['items']).intersection(row['sequence'] for row in following['items'])
        page.get_by_placeholder('Товар, код, номер операции').fill('несуществующийтовар_441231')
        self.button('Применить').click()
        expect(page.get_by_text('По выбранным условиям операций нет.')).to_be_visible()
        return {'rows': listing['totalCount'], 'pageSize': len(listing['items']), 'readMilliseconds': latency,
                'firstPageBytes': len(first.body()), 'viewId': listing['viewId']}

    def offline(self):
        assert self.page.goto(self.base).ok
        expect(self.button('Пауза')).to_be_enabled(timeout=25000)
        before = self.api()
        self.context.set_offline(True)
        try:
            expect(self.page.get_by_text('Связь с лавкой потеряна', exact=True)).to_be_visible(timeout=15000)
            expect(self.button('Скорость ×1')).to_be_disabled()
            self.shot('13-offline-snapshot')
        finally:
            self.context.set_offline(False)
        expect(self.button('Скорость ×1')).to_be_enabled(timeout=15000)
        expect(self.page.get_by_text('Связь с лавкой потеряна', exact=True)).to_have_count(0)
        assert self.api()['gameTimeMilliseconds'] == before['gameTimeMilliseconds']
        return {'pausedClockUnchanged': True}

    def absence(self):
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        before = self.api()
        for _ in range(12):
            pending = self.api()['returnSummary']
            if pending is None:
                break
            self.button('Понятно').click()
            self.until('prior report acknowledged', lambda: (self.api()['returnSummary'] or {}).get('id') != pending['id'])
        assert self.api()['returnSummary'] is None, 'Unexpected number of prior reports'
        self.page.goto('about:blank')
        self.page.wait_for_timeout(7500)
        assert self.page.goto(self.base).ok
        expect(self.page.get_by_role('heading', name='Итоги отсутствия')).to_be_visible(timeout=20000)
        summary = self.api()['returnSummary']
        assert summary['absentWallMilliseconds'] >= 6000 and summary['wasPaused'] and summary['advancedGameMilliseconds'] == 0, summary
        assert self.api()['gameTimeMilliseconds'] == before['gameTimeMilliseconds']
        self.shot('14-return-summary')
        self.button('Понятно').click()
        self.until('selected absence report acknowledged', lambda: (self.api()['returnSummary'] or {}).get('id') != summary['id'])
        return {'absentMilliseconds': summary['absentWallMilliseconds'], 'advance': summary['advancedGameMilliseconds']}

    def layout(self, width):
        self.page.set_viewport_size({'width': width, 'height': 900})
        self.page.emulate_media(reduced_motion='reduce')
        if self.page.url.rstrip('/') != self.base:
            assert self.page.goto(self.base).ok
        expect(self.button('Пауза')).to_be_enabled(timeout=25000)
        spans = {}
        for name in ('Смена', 'Товары', 'Закупки', 'Учёт', 'Управление', 'Кошелёк', 'Развитие', 'Сохранения'):
            self.nav(name)
            span = self.page.evaluate('({ viewport: document.documentElement.clientWidth, scroll: document.documentElement.scrollWidth })')
            spans[name] = span
        self.nav('Смена')
        self.page.locator('#workspace').focus()
        self.page.keyboard.press('Tab')
        focus = self.page.evaluate('''() => {
            const el = document.activeElement;
            const s = getComputedStyle(el);
            return {node: el.tagName, text: el.textContent.trim().slice(0, 80),
                    visible: el.matches(':focus-visible'), outline: s.outlineStyle, width: s.outlineWidth};
        }''')
        assert focus['visible'] and focus['outline'] != 'none' and focus['width'] != '0px', focus
        self.shot(f'14-shift-{width}px')
        assert all(x['scroll'] <= x['viewport'] for x in spans.values()), spans
        return {'widths': spans, 'keyboardFocus': focus}

    def run(self):
        if not self.check('first-launch', self.startup):
            return
        for label, method in (
            ('order-preview-refusal-reservation', self.order), ('same-command-after-lost-response', self.retry),
            ('price-sale-delivery-automation-full-day-learning', self.sale_and_automation),
            ('journal-filter-and-report', self.journal), ('finance-and-progression', self.finance_and_progress),
            ('backup-new-restore', self.saves),
        ):
            self.check(label, method)
        for days in (7, 30, 60):
            self.check(f'prepared-scenario-{days}', lambda: self.scenario(days))
        self.check('offline-local-server', self.offline)
        self.check('return-summary-after-paused-absence', self.absence)
        for width in (1440, 360, 320):
            self.check(f'layout-keyboard-{width}', lambda: self.layout(width))
        self.check('same-origin-requests', self.same_origin)

    def same_origin(self):
        assert not self.remote, sorted(self.remote)
        return {'externalRequests': 0}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--url', required=True, help='C# server using a fresh disposable save directory')
    parser.add_argument('--chromium', required=True, type=Path, help='Executable Chromium binary')
    parser.add_argument('--output', required=True, type=Path, help='New directory for reports and screenshots')
    parser.add_argument('--disposable-save', required=True, action='store_true', help='Confirm all game writes target a disposable save')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--queued-price-only', action='store_true', help='Run the old/new price scenario on its own fresh save')
    mode.add_argument('--sections-only', action='store_true', help='Recheck application sections against the existing exercised disposable save')
    mode.add_argument('--scenario-journal', metavar='ID', help='Check the journal of this existing completed scenario')
    args = parser.parse_args()
    target = urlsplit(args.url)
    if target.scheme != 'http' or target.hostname not in {'127.0.0.1', 'localhost', '::1'} or target.username or target.path not in {'', '/'}:
        parser.error('Use the root URL of the isolated local HTTP server')
    args.output.mkdir(parents=True, exist_ok=False)
    with sync_playwright() as playwright:
        with playwright.chromium.launch(executable_path=args.chromium.resolve(), headless=True) as browser:
            with browser.new_context(viewport={'width': 1440, 'height': 900}, locale='ru-RU') as context:
                acceptance = Acceptance(context, args.url, args.output)
                if args.queued_price_only:
                    if acceptance.check('first-launch', acceptance.startup):
                        acceptance.check('queued-price-survives-price-change', acceptance.queued_price)
                elif args.scenario_journal:
                    acceptance.check('large-scenario-journal', lambda: acceptance.scenario_journal(args.scenario_journal))
                elif args.sections_only:
                    assert acceptance.page.goto(acceptance.base).ok
                    expect(acceptance.button('Пауза')).to_have_attribute('aria-pressed', 'true', timeout=50000)
                    acceptance.check('journal-filter-and-report', acceptance.journal)
                    acceptance.check('finance-and-progression', acceptance.finance_and_progress)
                    acceptance.check('offline-local-server', acceptance.offline)
                    acceptance.check('return-summary-after-paused-absence', acceptance.absence)
                    acceptance.check('prepared-scenario-60', lambda: acceptance.scenario(60))
                    for width in (1440, 360, 320):
                        acceptance.check(f'layout-keyboard-{width}', lambda: acceptance.layout(width))
                    acceptance.check('same-origin-requests', acceptance.same_origin)
                else:
                    acceptance.run()
    return int(any(check['status'] != 'passed' for check in acceptance.results))


if __name__ == '__main__':
    sys.exit(main())
