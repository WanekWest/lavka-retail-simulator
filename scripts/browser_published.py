#!/usr/bin/env python3
"""Exercise the published Blazor WASM build on a disposable local C# server."""

import argparse
import json
import re
import sys
import time
from pathlib import Path
from urllib.parse import urlsplit

from playwright.sync_api import expect, sync_playwright

from browser_acceptance import Acceptance


def color_channels(css_color):
    values = [float(value) for value in re.findall(r'[\d.]+', css_color)]
    assert len(values) in (3, 4), css_color
    return [value / 255 for value in values[:3]], values[3] if len(values) == 4 else 1


def blend(foreground, background):
    channels, opacity = color_channels(foreground)
    return [channel * opacity + base * (1 - opacity) for channel, base in zip(channels, background)]


def luminance(rgb):
    linear = [value / 12.92 if value <= .04045 else ((value + .055) / 1.055) ** 2.4 for value in rgb]
    return sum(value * coefficient for value, coefficient in zip(linear, (.2126, .7152, .0722)))


def contrast(light, dark):
    a, b = sorted((luminance(light), luminance(dark)))
    return round((b + .05) / (a + .05), 2)


def measured(locator):
    return locator.evaluate('''el => {
        const style = getComputedStyle(el);
        const backgrounds = [];
        for (let parent = el; parent; parent = parent.parentElement) {
            backgrounds.push(getComputedStyle(parent).backgroundColor);
        }
        return {text: el.textContent.trim().slice(0, 75), color: style.color, backgrounds,
            outline: style.outlineColor, outlineWidth: style.outlineWidth, border: style.borderTopColor,
            visibleFocus: el.matches(':focus-visible'), fontSize: style.fontSize, disabled: el.disabled ?? false};
    }''')


def backgrounds(sample):
    bg = [1, 1, 1]
    for value in reversed(sample['backgrounds'][1:]):
        bg = blend(value, bg)
    return bg, blend(sample['backgrounds'][0], bg)


class PublishedAcceptance(Acceptance):
    hub = re.compile(r'/hubs/game(?:[/?]|$)')
    api_route = '**/api/v1/**'

    def __init__(self, context, base, output):
        super().__init__(context, base, output)
        self.blocked_remote = []
        self.blocked_hub = []
        self.blocked_api = []
        self.hub_frames = []
        self.hub_event_times = []
        self.context.route('**/*', self.local_network_only)
        self.context.route(self.hub, self.deny_hub)
        self.page.on('websocket', lambda socket: socket.on('framereceived', lambda frame: self.record_frame(socket.url, frame)))

    def local_network_only(self, route):
        target = urlsplit(route.request.url)
        if target.scheme in {'http', 'https'} and target.hostname not in {'127.0.0.1', 'localhost', '::1'}:
            self.blocked_remote.append(route.request.url)
            route.abort('internetdisconnected')
        else:
            route.continue_()

    def deny_hub(self, route):
        self.blocked_hub.append(route.request.url)
        route.abort('connectionrefused')

    def deny_api(self, route):
        self.blocked_api.append(route.request.url)
        route.abort('connectionrefused')

    def record_frame(self, url, frame):
        if not self.hub.search(url):
            return
        received = frame.decode() if isinstance(frame, bytes) else frame
        for raw in received.split('\x1e'):
            if raw and json.loads(raw).get('target') == 'StateChanged':
                self.hub_frames.append(raw)
                self.hub_event_times.append(time.monotonic())

    def published_trade(self):
        self.nav('Смена')
        initial = self.page.locator('.clock-reading').inner_text()
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        with self.page.expect_response(lambda r: r.url.endswith('/api/v1/game') and r.request.method == 'GET' and r.ok, timeout=15000):
            self.until('visible clock advances without SignalR', lambda: self.page.locator('.clock-reading').inner_text() != initial, timeout=12)
        assert self.blocked_hub and not self.hub_frames
        delivered = self.until('published backend delivered and sold', lambda: self.api(f'operations?relatedId={self.order_id}')['items'] if self.api('operations?type=sale')['items'] and not self.store()['orders'] else None, timeout=40)
        assert any(op['type'] == 'delivery' and op['quantityDelta'] == 10 and op['cashDelta'] == -32000 for op in delivered)
        self.button('Последний чек').click()
        expect(self.page.locator('#receipt-title')).to_have_text('Продажа')
        self.shot('published-sale')
        self.button('Закрыть').click()
        self.context.unroute(self.hub, self.deny_hub)
        self.until('reconnected SignalR sends StateChanged', lambda: self.hub_frames, timeout=18)
        self.context.route(self.api_route, self.deny_api)
        try:
            expect(self.page.get_by_text('Связь с лавкой потеряна', exact=True)).to_be_visible(timeout=15000)
            expect(self.button('Пауза')).to_be_disabled()
            expect(self.page.get_by_role('heading', name='Торговая смена')).to_be_visible()
            self.shot('published-api-offline')
        finally:
            self.context.unroute(self.api_route, self.deny_api)
        expect(self.button('Пауза')).to_be_enabled(timeout=20000)
        expect(self.page.get_by_text('Связь с лавкой потеряна', exact=True)).to_have_count(0)
        self.button('Пауза').click()
        expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        return {'hubRequestsBlocked': len(self.blocked_hub), 'pushFramesAfterRecovery': len(self.hub_frames),
                'apiRequestsBlocked': len(self.blocked_api), 'saleAndDelivery': True}

    def hub_rate(self):
        self.nav('Смена')
        self.context.unroute(self.hub, self.deny_hub)
        self.button('Скорость ×4').click()
        expect(self.button('Скорость ×4')).to_have_attribute('aria-pressed', 'true')
        try:
            self.until('SignalR StateChanged active', lambda: self.hub_event_times, timeout=18)
            start = time.monotonic()
            self.page.wait_for_timeout(10000)
            end = time.monotonic()
            events = [value for value in self.hub_event_times if start <= value <= end]
            left = 0
            maximum = 0
            for right, seen in enumerate(events):
                while seen - events[left] >= 1:
                    left += 1
                maximum = max(maximum, right - left + 1)
            report = {'durationSeconds': round(end - start, 3), 'stateChangedEvents': len(events),
                      'maxRolling1000ms': maximum, 'window': 'half-open, counted from browser arrival',
                      'eventOffsetsMilliseconds': [round((value - start) * 1000, 1) for value in events]}
            assert len(events) >= 4 and maximum <= 2, report
            return report
        finally:
            self.button('Пауза').click()
            expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')

    def all_sections(self):
        headings = {'Смена': 'Торговая смена', 'Товары': 'Цена продажи', 'Закупки': 'Заказать товар',
                    'Учёт': 'Сверка периода', 'Управление': 'Почему изменился прогноз',
                    'Кошелёк': 'Кошелёк и кассы', 'Развитие': 'Развитие', 'Сохранения': 'Сохранения'}
        for section, heading in headings.items():
            self.nav(section)
            expect(self.page.get_by_role('heading', name=heading, exact=True)).to_be_visible(timeout=15000)
            if section == 'Управление':
                self.button('Обновления прогноза').click()
                expect(self.page.locator('.automation-history')).to_be_visible()
            if section == 'Сохранения':
                expect(self.page.get_by_text('Резервных копий пока нет.')).to_be_visible()
        return list(headings)

    def accessibility(self, require_boundaries=False):
        self.nav('Смена')
        self.page.get_by_label('Партия, шт.').fill('3')
        expect(self.button('Оформить заказ')).to_be_enabled()
        rows = {}
        for label, element in (
            ('body heading', self.page.get_by_role('heading', name='Торговая смена')),
            ('muted metric', self.page.locator('.metrics dt').first),
            ('enabled primary', self.button('Оформить заказ')),
            ('enabled subtle', self.button('Проверить')),
            ('enabled input', self.page.get_by_label('Партия, шт.')),
            ('enabled select', self.page.get_by_label('Товар для закупки')),
            ('enabled active speed', self.button('Пауза')),
            ('inactive navigation', self.page.locator('nav .nav-button').filter(has_text='Товары')),
        ):
            sample = measured(element)
            assert not sample['disabled'], label
            adjacent, local = backgrounds(sample)
            sample['textContrast'] = contrast(blend(sample['color'], local), local)
            if label in ('enabled input', 'enabled select', 'enabled subtle'):
                sample['controlBorderContrast'] = contrast(blend(sample['border'], adjacent), adjacent)
                if require_boundaries:
                    assert sample['controlBorderContrast'] >= 3, (label, sample)
            rows[label] = sample
        assert all(row['textContrast'] >= 4.5 for row in rows.values()), rows
        self.page.get_by_label('Партия, шт.').focus()
        self.page.keyboard.press('Tab')
        focused = measured(self.page.locator(':focus'))
        adjacent, _ = backgrounds(focused)
        focused['outlineContrast'] = contrast(blend(focused['outline'], adjacent), adjacent)
        assert focused['visibleFocus'] and focused['outlineWidth'] == '2px' and focused['outlineContrast'] >= 3
        rows['focus'] = focused
        if require_boundaries:
            self.shot('published-updated-form-contrast')
        return rows

    def reduced_motion(self):
        self.nav('Смена')
        self.page.emulate_media(reduced_motion='no-preference')
        self.button('Скорость ×1').click()
        expect(self.button('Скорость ×1')).to_have_attribute('aria-pressed', 'true')
        expect(self.page.locator('.shop-floor')).not_to_have_class(re.compile(r'\bscene-still\b'))
        shopper = self.page.locator('.shop-floor .shopper').first
        expect(shopper).to_be_visible(timeout=25000)
        css = '''el => {const style = getComputedStyle(el); return {animation: style.animationName,
                  transition: style.transitionDuration, media: matchMedia('(prefers-reduced-motion: reduce)').matches};}'''
        try:
            before = shopper.evaluate(css)
            self.page.emulate_media(reduced_motion='reduce')
            after = shopper.evaluate(css)
        finally:
            self.button('Пауза').click()
            expect(self.button('Пауза')).to_have_attribute('aria-pressed', 'true')
        assert before['animation'] != 'none' and not before['media'], before
        assert after == {'animation': 'none', 'transition': '0s', 'media': True}, after
        return {'fullMotion': before, 'reducedMotion': after}

    def image_fallback(self):
        blocked = []
        art = re.compile(r'/art/[^/?]+\.(png|svg|webp)(?:[?]|$)')

        def deny_images(route):
            blocked.append(route.request.url)
            route.abort('failed')

        self.context.route(art, deny_images)
        try:
            assert self.page.goto(self.base).ok
            expect(self.page.get_by_role('heading', name='Торговая смена')).to_be_visible(timeout=25000)
            expect(self.page.get_by_role('heading', name='Заказать товар')).to_be_visible()
            expect(self.page.locator('.shelf-button').first).to_have_text(re.compile('Хлеб'))
            expect(self.page.get_by_label('Партия, шт.')).to_be_enabled()
            expect(self.button('Проверить')).to_be_enabled()
            assert blocked
            self.shot('published-no-images')
        finally:
            self.context.unroute(art, deny_images)
        return {'requestsBlocked': len(blocked), 'stockAndOrderControls': 'visible and enabled'}

    def scenario_labels(self):
        result = self.scenario(7)
        expect(self.page.get_by_text('Денежные и товарные операции', exact=True)).to_be_visible()
        expect(self.page.get_by_text('Время вычислений', exact=True)).to_be_visible()
        expect(self.page.get_by_text('Время вычислений не включает сохранение истории и ожидание между пакетами.', exact=True)).to_be_visible()
        expect(self.page.get_by_text(re.compile('Обновить срез')).first).to_be_visible()
        self.shot('published-scenario-edited-labels')
        return result

    def growth_scenes(self):
        assert self.page.goto(self.base).ok
        expect(self.button('Пауза')).to_be_enabled(timeout=45000)
        snapshot = self.api()
        observed = []
        assert snapshot['stores'], 'No store in real scenario save'
        for store in snapshot['stores']:
            stage = store['stage']
            self.page.get_by_label('Активная точка').select_option(store['id'])
            self.nav('Смена')
            scene = self.page.locator('.shop-art')
            expect(scene).to_have_attribute('src', f'art/{stage}-background.png')
            self.until('real scene image decoded', lambda: scene.evaluate('img => img.complete && img.naturalWidth > 0'))
            expect(self.page.get_by_role('heading', name='Торговая смена')).to_be_visible()
            self.shot(f'published-{stage}-scene')
            observed.append({'store': store['id'], 'stage': stage, 'image': scene.get_attribute('src'),
                             'visibleStockButtons': self.page.locator('.shelf-button').count()})
        if len(snapshot['stores']) > 1:
            self.nav('Кошелёк')
            expect(self.page.get_by_role('heading', name='Кассы точек')).to_be_visible()
            for store in snapshot['stores']:
                expect(self.page.get_by_text(store['name'], exact=False).last).to_be_visible()
            self.shot('published-two-store-finance')
        return observed

    def zoom_200(self):
        self.page.emulate_media(reduced_motion='reduce')
        # Chromium's 2x device scale at half the CSS viewport reproduces 200% page zoom layout.
        # This headless shell has no browser zoom toolbar or independent text sizing control.
        widths = {}
        for section in ('Смена', 'Товары', 'Закупки', 'Учёт', 'Управление', 'Кошелёк', 'Развитие', 'Сохранения'):
            self.nav(section)
            widths[section] = self.page.evaluate('''() => ({viewport: innerWidth, page: document.documentElement.scrollWidth,
                deviceScale: devicePixelRatio, headingHeight: document.querySelector('main h1').getBoundingClientRect().height})''')
        self.nav('Закупки')
        self.page.get_by_label('Партия, шт.').fill('2')
        expect(self.button('Оформить заказ')).to_be_enabled()
        self.shot('published-zoom-200')
        assert all(row['page'] <= row['viewport'] and row['deviceScale'] == 2 for row in widths.values()), widths
        return widths


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--url', required=True)
    parser.add_argument('--chromium', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--disposable-save', action='store_true', required=True)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--growth-scenes', action='store_true', help='Render real trading scenes from a disposable HTTP progression save')
    mode.add_argument('--accessibility-only', action='store_true', help='Recheck contrast and motion on an existing paused save')
    mode.add_argument('--release-fixes', action='store_true', help='Require updated contrast and scenario labels')
    args = parser.parse_args()
    target = urlsplit(args.url)
    if target.scheme != 'http' or target.hostname not in {'127.0.0.1', 'localhost', '::1'} or target.username or target.path not in ('', '/'):
        parser.error('Use the root URL of the isolated local HTTP server')
    args.output.mkdir(parents=True, exist_ok=False)
    with sync_playwright() as playwright:
        with playwright.chromium.launch(executable_path=args.chromium.resolve(), headless=True) as browser:
            with browser.new_context(viewport={'width': 1440, 'height': 900}, locale='ru-RU', service_workers='block') as context:
                acceptance = PublishedAcceptance(context, args.url, args.output)
                if args.growth_scenes:
                    return int(not acceptance.check('published-http-progression-scenes', acceptance.growth_scenes))
                if args.accessibility_only or args.release_fixes:
                    assert acceptance.page.goto(acceptance.base).ok
                    expect(acceptance.button('Пауза')).to_have_attribute('aria-pressed', 'true', timeout=45000)
                    acceptance.check('published-computed-text-and-focus-contrast',
                                     lambda: acceptance.accessibility(require_boundaries=args.release_fixes))
                    if args.release_fixes:
                        acceptance.check('published-updated-scenario-labels', acceptance.scenario_labels)
                        acceptance.check('published-state-changed-1s-window', acceptance.hub_rate)
                    else:
                        acceptance.check('published-computed-reduced-motion', acceptance.reduced_motion)
                    return int(any(check['status'] != 'passed' for check in acceptance.results))
                if not acceptance.check('published-cold-boot-local-only', acceptance.startup):
                    return 1
                if acceptance.check('published-order-reservation', acceptance.order):
                    acceptance.check('published-sale-and-http-signalr-recovery', acceptance.published_trade)
                acceptance.check('published-eight-sections', acceptance.all_sections)
                acceptance.check('published-computed-text-and-focus-contrast', acceptance.accessibility)
                acceptance.check('published-computed-reduced-motion', acceptance.reduced_motion)
                acceptance.check('published-seven-day-scenario', lambda: acceptance.scenario(7))
                acceptance.check('published-image-fallback', acceptance.image_fallback)
                acceptance.check('published-same-origin-requests', acceptance.same_origin)
                results = list(acceptance.results)
            with browser.new_context(viewport={'width': 720, 'height': 450}, device_scale_factor=2, locale='ru-RU', service_workers='block') as context:
                zoom = PublishedAcceptance(context, args.url, args.output)
                zoom.results = results
                zoom.remote.update(acceptance.remote)
                zoom.page_errors.extend(acceptance.page_errors)
                assert zoom.page.goto(zoom.base).ok
                expect(zoom.button('Пауза')).to_have_attribute('aria-pressed', 'true', timeout=45000)
                zoom.check('published-equivalent-200-percent-zoom', zoom.zoom_200)
                zoom.write()
    return int(any(check['status'] != 'passed' for check in results))


if __name__ == '__main__':
    sys.exit(main())
