#!/usr/bin/env python3
"""Check the published client with multiple tabs and filters on disposable SQLite saves."""

import argparse
import json
import sqlite3
import sys
import time
from decimal import Decimal
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import expect, sync_playwright

from browser_acceptance import Acceptance


LIVE_SCOPE = '00000000-0000-0000-0000-000000000000'


class CrossTabAndSearch(Acceptance):
    def __init__(self, context, base, output, database):
        super().__init__(context, base, output)
        self.database = database

    def database_rows(self, sql, values=()):
        with sqlite3.connect(self.database.resolve().as_uri() + '?mode=ro', uri=True) as connection:
            return connection.execute(sql, values).fetchall()

    def clock(self):
        return json.loads(self.database_rows('SELECT Clock FROM Saves')[0][0])

    def load(self, page):
        page.set_default_timeout(8000)
        assert page.goto(self.base).ok
        expect(page.get_by_role('button', name='Пауза', exact=True)).to_be_enabled(timeout=45000)

    def both_tabs(self):
        first = self.page
        self.load(first)
        second = self.context.new_page()
        self.load(second)
        self.until('two actual presence leases', lambda: len(self.clock()['leases']) == 2)
        assert self.api()['returnSummary'] is None
        self.nav('Товары')
        original = self.product(self.store())['price']
        revised = original + 100
        first.locator('#sale-price').fill(str(revised // 100))
        self.button('Сохранить цену').click()
        self.until('changed catalog price persisted', lambda: self.product(self.store())['price'] == revised)
        expect(first.locator('#sale-price')).to_have_value(str(revised // 100))
        second.get_by_role('button', name='Товары', exact=True).click()
        expect(second.get_by_role('row').filter(has_text='Хлеб')).to_contain_text(f'{revised // 100} ₽')
        both = (first.locator('.clock-reading'), second.locator('.clock-reading'))
        before = [clock.inner_text() for clock in both]
        self.button('Скорость ×4').click()
        expect(first.get_by_role('button', name='Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        expect(second.get_by_role('button', name='Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        self.until('both clocks advance', lambda: all(clock.inner_text() != value for clock, value in zip(both, before)))
        closed_clock = both[1].inner_text()
        first.close(run_before_unload=True)
        self.page = second
        self.until('first closed while second keeps one lease', lambda: len(self.clock()['leases']) == 1)
        self.until('surviving tab still advances', lambda: second.locator('.clock-reading').inner_text() != closed_clock)
        second.wait_for_timeout(6500)
        retained = self.clock()
        assert retained['speed'] == 4 and len(retained['leases']) == 1 and not retained['returns'] and retained['away'] is None, retained
        expect(second.get_by_role('heading', name='Итоги отсутствия')).to_have_count(0)
        second.close(run_before_unload=True)
        time.sleep(8)
        alone = self.clock()
        assert not alone['leases'] and alone['away'] is not None, alone
        returning = self.context.new_page()
        self.page = returning
        self.load(returning)
        expect(returning.get_by_role('heading', name='Итоги отсутствия')).to_be_visible(timeout=25000)
        companion = self.context.new_page()
        self.load(companion)
        expect(companion.get_by_role('heading', name='Итоги отсутствия')).to_be_visible(timeout=25000)
        self.until('new two real leases', lambda: len(self.clock()['leases']) == 2)
        reports = self.clock()['returns']
        assert len(reports) == 1 and reports[0]['advancedGameMilliseconds'] > 0, reports
        self.button('Пауза').click()
        expect(returning.get_by_role('button', name='Пауза', exact=True)).to_have_attribute('aria-pressed', 'true')
        expect(companion.get_by_role('button', name='Пауза', exact=True)).to_have_attribute('aria-pressed', 'true')
        self.until('both returned clocks converge', lambda: returning.locator('.clock-reading').inner_text() == companion.locator('.clock-reading').inner_text())
        for page in (returning, companion):
            page.get_by_role('button', name='Товары', exact=True).click()
            expect(page.get_by_role('row').filter(has_text='Хлеб')).to_contain_text(f'{revised // 100} ₽')
        self.nav('Смена')
        self.shot('published-multiple-tabs-return')
        self.button('Понятно').click()
        expect(returning.get_by_role('heading', name='Итоги отсутствия')).to_have_count(0)
        expect(companion.get_by_role('heading', name='Итоги отсутствия')).to_have_count(0)
        assert not self.clock()['returns']
        return {'priceKopecks': revised, 'openLeasesBeforeClose': 2, 'leasesAfterFirstClose': 1,
                'survivingSpeed': retained['speed'], 'reportsAfterLastClose': len(reports),
                'returnedClock': returning.locator('.clock-reading').inner_text(),
                'report': {key: reports[0][key] for key in ('id', 'absentWallMilliseconds', 'advancedGameMilliseconds')}}

    @staticmethod
    def kopecks(text):
        return int(Decimal(text.replace('−', '-').replace('₽', '').replace(',', '.').replace('\xa0', '').replace(' ', '')) * 100)

    def search_and_filters(self):
        self.load(self.page)
        self.page.get_by_label('Активная точка').select_option('station')
        self.nav('Товары')
        query = self.page.get_by_placeholder('Название или код')
        catalog = self.page.locator('.table-scroll tbody tr')
        hits = {}
        for term in ('Вода', 'water'):
            query.fill(term)
            with self.page.expect_response(lambda response: '/stock?' in response.url and parse_qs(urlsplit(response.url).query).get('q') == [term]) as loaded:
                self.button('Найти').click()
            assert loaded.value.ok, loaded.value.text()
            results = loaded.value.json()
            assert [product['id'] for product in results] == ['water'], results
            expect(catalog).to_have_count(1)
            expect(catalog.first).to_contain_text('Вода')
            expect(catalog.first).to_contain_text('water')
            hits[term] = {'sku': results[0]['id'], 'stock': results[0]['stock']}
        query.fill('неттакоготовара0000')
        self.button('Найти').click()
        expect(self.page.get_by_text('По выбранным условиям товаров нет.')).to_be_visible()
        self.nav('Учёт')
        form = self.page.locator('.journal-filters')
        for option in ('home', 'water', 'sale'):
            form.locator('select').filter(has=self.page.locator(f'option[value="{option}"]')).select_option(option)
        form.get_by_placeholder('Начало игры').fill('2')
        form.get_by_placeholder('Текущий день').fill('5')
        expected = {'storeId': ['home'], 'productId': ['water'], 'type': ['sale'], 'fromDay': ['2'], 'toDay': ['5']}
        with self.page.expect_response(lambda r: '/operations?' in r.url and all(parse_qs(urlsplit(r.url).query).get(key) == value for key, value in expected.items())) as filtered:
            self.button('Применить').click()
        response = filtered.value
        assert response.ok, response.text()
        listing = response.json()
        sql = self.database_rows('''SELECT COUNT(*), SUM(Cash), SUM(Revenue), SUM(Profit) FROM History
            WHERE Scope = ? AND Stream = 'op' AND Site = ? AND Sku = ? AND Kind = ? AND Day BETWEEN ? AND ? AND Seq <= ?''',
            (LIVE_SCOPE, 'home', 'water', 'sale', 2, 5, listing['snapshotSequence']))[0]
        assert sql == tuple(listing[key] for key in ('totalCount', 'cashDelta', 'revenue', 'profit')), (sql, listing)
        assert sql[0] > 50 and len(listing['items']) == 50
        assert all(row['storeId'] == 'home' and row['productId'] == 'water' and row['type'] == 'sale' and 2 <= row['tradingDay'] <= 5 for row in listing['items'])
        self.button('Журнал операций').click()
        expect(self.page.locator('.journal-metrics dd').first).to_have_text(str(sql[0]))
        metrics = self.page.locator('.journal-metrics dd').all_text_contents()
        assert (int(metrics[0]), *(self.kopecks(value) for value in metrics[1:])) == sql, metrics
        self.shot('published-compound-journal-filters')
        self.button('Дальше').click()
        expect(self.page.get_by_text('Страница 2', exact=True)).to_be_visible()
        expect(self.page.locator('.table-scroll tbody tr')).to_have_count(sql[0] - 50)
        self.page.get_by_placeholder('Товар, код, номер операции').fill('неттакойоперации0000')
        self.button('Применить').click()
        expect(self.page.get_by_text('По выбранным условиям операций нет.')).to_be_visible()
        expect(self.page.locator('.journal-metrics dd').first).to_have_text('0')
        return {'branchCatalogMatches': hits, 'filters': expected, 'snapshotSequence': listing['snapshotSequence'],
                'total': sql[0], 'cashKopecks': sql[1], 'revenueKopecks': sql[2], 'profitKopecks': sql[3],
                'firstPage': 50, 'secondPage': sql[0] - 50, 'emptySearchVisible': True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--url', required=True)
    parser.add_argument('--chromium', type=Path, required=True)
    parser.add_argument('--database', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--case', choices=('tabs', 'search'), required=True)
    parser.add_argument('--disposable-save', action='store_true', required=True)
    args = parser.parse_args()
    target = urlsplit(args.url)
    if target.scheme != 'http' or target.hostname not in {'127.0.0.1', 'localhost', '::1'} or target.username or target.path not in ('', '/'):
        parser.error('Use the root URL of the isolated local HTTP server')
    args.output.mkdir(parents=True, exist_ok=False)
    with sync_playwright() as playwright:
        with playwright.chromium.launch(executable_path=args.chromium.resolve(), headless=True) as browser:
            with browser.new_context(viewport={'width': 1440, 'height': 900}, locale='ru-RU') as context:
                test = CrossTabAndSearch(context, args.url, args.output, args.database)
                callback = test.both_tabs if args.case == 'tabs' else test.search_and_filters
                return int(not test.check(f'published-{args.case}', callback))


if __name__ == '__main__':
    sys.exit(main())
