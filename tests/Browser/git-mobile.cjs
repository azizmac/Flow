// Запуск и зависимости описаны в docs/QA_git_isolated.md.
// Каждому прогону нужны собственные БД, экземпляр Flow и профиль браузера.
const { chromium, devices } = require('playwright');
const assert = require('node:assert/strict');
const { execFileSync, spawn } = require('node:child_process');
const { randomUUID } = require('node:crypto');
const { mkdtempSync, readFileSync, rmSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { resolve, join } = require('node:path');
const { createInterface } = require('node:readline');
const { setTimeout: delay } = require('node:timers/promises');

const api = resolve(__dirname, '../../src/Flow.Api');
const assembly = resolve(process.argv[2] || join(api, 'bin/Debug/net10.0/Flow.Api.dll'));
const board = 'f1020000-0000-0000-0000-000000000001';
const task = 'f1020000-0000-0000-0000-000000000002';

function docker(args, options) {
    return execFileSync('docker', args, { windowsHide: true, encoding: 'utf8', ...options }).trim();
}

function startFlow(port, postgresPassword, password, keys, catalog) {
    // У стенда нет настроек рабочего хоста, включая альтернативные имена строк подключения.
    const system = Object.fromEntries(
        Object.entries(process.env).filter(([name]) =>
            /^(PATH|SystemRoot|ProgramFiles|LocalAppData|USERPROFILE|HOME|TEMP|TMP|TMPDIR|LANG|DOTNET_ROOT)$/i.test(name)
        )
    );
    return spawn('dotnet', [assembly], {
        cwd: api,
        windowsHide: true,
        stdio: ['ignore', 'pipe', 'inherit'],
        env: {
            ...system,
            ASPNETCORE_ENVIRONMENT: 'Development',
            DOTNET_ENVIRONMENT: 'Development',
            ASPNETCORE_URLS: 'http://127.0.0.1:0',
            ConnectionStrings__Postgres:
                'Host=127.0.0.1;Port=' + port + ';Database=flow_git_qa;Username=postgres;Password=' + postgresPassword,
            DataProtection__KeysPath: keys,
            Auth__UseEphemeralKeys: 'true',
            Auth__Issuer: 'http://127.0.0.1',
            Bootstrap__Enabled: 'true',
            Bootstrap__Username: 'flowqa',
            Bootstrap__Password: password,
            Bootstrap__Email: 'flowqa@example.invalid',
            Scm__WorkerEnabled: 'false',
            Smtp__Enabled: 'false',
            ...(catalog?.environment ?? { OpenCode__Enabled: 'false' }),
            Recurrence__Enabled: 'false',
            Search__Enabled: 'true',
            Search__Embeddings__Enabled: 'false',
            Search__Indexing__Enabled: 'true',
            Search__Indexing__PollIntervalSeconds: '1',
            Logging__LogLevel__Default: 'Warning',
            'Logging__LogLevel__Microsoft.Hosting.Lifetime': 'Information',
        },
    });
}

async function listening(server) {
    const timeout = setTimeout(() => server.kill(), 90000);
    try {
        for await (const line of createInterface({ input: server.stdout })) {
            const url = line.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/);
            if (url) return url[1];
        }
        throw new Error('Flow не запустился. Проверьте сборку и доступность Docker.');
    } finally {
        clearTimeout(timeout);
    }
}

async function run(checks, { openCode = false } = {}) {
    const keys = mkdtempSync(join(tmpdir(), 'flow-qa-'));
    const postgresPassword = randomUUID();
    const password = randomUUID();
    let container, server, browser, catalog;
    try {
        container = docker(
            [
                'run',
                '-d',
                '--rm',
                '-e',
                'POSTGRES_PASSWORD',
                '-e',
                'POSTGRES_DB=flow_git_qa',
                '-p',
                '127.0.0.1::5432',
                'pgvector/pgvector:pg16',
            ],
            { env: { ...process.env, POSTGRES_PASSWORD: postgresPassword } }
        );
        const port = docker(['port', container, '5432/tcp']).split(':').at(-1);
        if (openCode) catalog = await require('./opencode-settings.cjs').serveCatalog();
        server = startFlow(port, postgresPassword, password, keys, catalog);
        const baseURL = await listening(server);
        const sql = (input) =>
            docker(
                ['exec', '-i', container, 'psql', '-XAt', '-v', 'ON_ERROR_STOP=on', '-U', 'postgres', '-d', 'flow_git_qa'],
                { input }
            );
        // Настоящая схема аутентификации хоста. В ApiFixture она заменена на JwtBearer.
        const anonymous = await fetch(baseURL + '/api/hooks/git/' + randomUUID(), { method: 'POST', redirect: 'manual' });
        assert.equal(anonymous.status, 401);
        assert.match(anonymous.headers.get('www-authenticate'), /^Bearer\b/);
        sql(readFileSync(join(__dirname, 'git-mobile.sql')));
        for (let n = 0; sql('SELECT count(*) FROM "SearchChunks" WHERE "SourceType"=6') !== '9'; n++) {
            if (n === 60) throw new Error('Индексатор не обработал 2 PR и 7 коммитов');
            await delay(500);
        }
        browser = await chromium.launch();
        const context = await browser.newContext({
            baseURL,
            permissions: ['clipboard-read', 'clipboard-write'],
            viewport: { width: 1440, height: 900 },
        });
        const isolate = (route) => {
            const url = new URL(route.request().url());
            if (url.origin === baseURL) return route.continue();
            if (url.hostname === 'git.example.invalid') return route.fulfill({ body: 'QA' });
            return route.abort();
        };
        await context.route('**/*', isolate);
        const page = await context.newPage();
        page.setDefaultTimeout(10000);
        const errors = [];
        context.on('weberror', (error) => errors.push(error.error().message));
        await page.goto('/boards');
        await page.locator('#Input_Login').fill('flowqa');
        await page.locator('#Input_Password').fill(password);
        await page.locator('button[type=submit]').first().click();
        const updated = randomUUID();
        await page.locator('#Input_CurrentPassword').fill(password);
        await page.locator('#Input_NewPassword').fill(updated);
        await page.locator('#Input_ConfirmPassword').fill(updated);
        await page.locator('button[type=submit]').first().click();
        await page.locator('.sb-item[title=Проекты]').first().waitFor();
        await checks({ page, board, task, context, browser, baseURL, isolate, errors, catalog });
        assert.deepEqual(errors, []);
    } finally {
        try {
            if (browser) await browser.close();
        } finally {
            if (server) server.kill();
            catalog?.close();
            if (container) docker(['stop', '-t', '3', container]);
            rmSync(keys, { recursive: true, force: true });
        }
    }
}

async function checkGit(page, context) {
    const byText = (text) => page.getByText(text, { exact: true });
    const development = async () => {
        const rows = page.locator('.dev-row');
        await rows.first().waitFor();
        assert.equal(await rows.count(), 7);
        assert.match(await rows.nth(0).innerText(), /PR #42[\s\S]*открыт[\s\S]*dev → main/);
        assert.match(await rows.nth(1).innerText(), /PROJ-1-demo/);
        assert.match(await rows.nth(2).innerText(), /a1b2c37/);
        assert.match(await rows.nth(6).innerText(), /a1b2c33/);
        assert.equal(await rows.locator('.dev-title b, .dev-title a').count(), 0);
        for (const i of [0, 2]) {
            assert.match(await rows.nth(i).innerText(), /<b>текст<\/b> \[тест\]\(https:\/\/link.example.invalid\)/);
            assert.equal(await rows.nth(i).getAttribute('target'), '_blank');
            assert.equal(await rows.nth(i).getAttribute('rel'), 'noopener noreferrer');
        }
        const branch = byText('Ветка');
        await branch.click();
        await byText('Команда скопирована').first().waitFor();
        assert.equal(await page.evaluate(() => navigator.clipboard.readText()), 'git checkout -b PROJ-1-test-zadachi');
        assert.equal(await page.locator('.hint').filter({ hasText: 'и ещё' }).textContent(), 'и ещё 2 коммита');
    };
    await page.goto('/tasks/' + task);
    await development();
    await byText('Скопировать ссылку').click();
    await byText('Ссылка скопирована').waitFor();
    assert.equal(await page.evaluate(() => navigator.clipboard.readText()), page.url());
    const popup = context.waitForEvent('page');
    await page.locator('.dev-row').first().click();
    const pr = await popup;
    await pr.waitForURL('https://git.example.invalid/flow/pull/42');
    assert.equal(await pr.evaluate(() => window.opener), null);
    await pr.close();
    await byText('Flow Bot').first().waitFor();
    assert.equal(await page.locator('.tl-source a').getAttribute('href'), 'https://git.example.invalid/flow/pull/42');
    console.log('Task, timeline, clipboard OK');

    const checkBadges = async () => {
        await page.locator('.pr-chip.open').first().waitFor();
        assert.equal(await page.locator('.pr-chip.open').first().getAttribute('title'), 'Последний PR: открыт');
        assert.equal(await page.locator('.pr-chip.merged').first().getAttribute('title'), 'Последний PR: влит');
    };
    await page.goto('/boards/' + board + '?view=list');
    await checkBadges();
    await page.locator('.task-row').filter({ hasText: 'PROJ-1' }).first().click();
    await development();
    await page.keyboard.press('Escape');
    await page.locator('.dev-row').first().waitFor({ state: 'hidden' });
    await page.goto('/boards/' + board + '?view=board');
    await checkBadges();
    console.log('List, drawer, board OK');

    await page.goto('/search?q=Orchid');
    const results = page.locator('a.sr-row');
    await results.first().waitFor();
    await page.getByRole('tab', { name: 'Разработка' }).click();
    await page.waitForURL(/type=development/i);
    await results.first().waitFor();
    assert.equal(await results.count(), 1);
    assert.match(await results.first().innerText(), /PROJ-1/);
    assert.match(await results.first().innerText(), /<b>текст<\/b>/);
    assert.equal(await results.locator('b, a').count(), 0);
    await page.getByText('С закрытыми', { exact: true }).click();
    await results.nth(1).waitFor();
    assert.equal(await results.filter({ hasText: 'PROJ-2' }).locator('.archived-chip').count(), 1);
    const projectFilter = page.locator('.status-sel[title="Фильтр по проекту"]');
    await projectFilter.click();
    await byText('Другой проект').click();
    await byText('Ничего не нашлось').waitFor();
    await projectFilter.click();
    await byText('Стенд Git').click();
    await results.filter({ hasText: 'PROJ-1' }).click();
    await page.waitForURL('**/tasks/' + task);
    await page.locator('.dev-row').first().waitFor();
    await page.goto('/search?q=Lotus&type=development&board=' + board);
    await results.first().waitFor();
    assert.match(await results.first().innerText(), /a1b2c3/);
    assert.match(await results.first().innerText(), /<b>текст<\/b>/);
    assert.equal(await results.locator('b, a').count(), 0);
    await results.first().click();
    await page.waitForURL('**/tasks/' + task);
    console.log('Search and navigation OK');

    await page.goto('/settings?tab=integrations');
    await byText('1 ошибка').click();
    await byText('Сбой тестовой доставки').waitFor();
    await page.getByRole('radio', { name: 'Ошибки' }).click();
    await byText('Сбой тестовой доставки').waitFor();
    await byText('pull request').waitFor({ state: 'hidden' });
    await byText('Повторить').click();
    await byText('Таких доставок нет').waitFor();
    await page.getByRole('radio', { name: 'В очереди' }).click();
    await byText('push').waitFor();
    await byText('Дозагрузить историю').click();
    await byText('Дозагрузка истории поставлена в очередь').waitFor();
    await byText('дозагрузка истории').waitFor();
    await byText('Закрыть').click();
    await page.locator('[title="Доставки вебхуков и дозагрузка истории"]').filter({ hasText: 'доставки' }).waitFor();
    console.log('Failures, retry, backfill OK');
}

async function checkDesktop(page) {
    const projects = page.locator('.sb-item[title=Проекты]:visible');
    const tasks = page.locator('.sb-item[title=Задачи]:visible');
    await projects.click();
    await page.waitForURL('**/boards');
    await projects.focus();
    await page.keyboard.press('Tab');
    assert.equal(await tasks.evaluate((el) => el === document.activeElement && el.matches(':focus-visible')), true);
    await page.keyboard.press('Enter');
    await page.waitForURL('**/tasks');
    await page.locator('.sb-item[title=Люди]:visible').click();
    await page.waitForURL('**/users');
    console.log('Mouse, Tab, Enter OK');
}

async function checkMobile(browser, baseURL, isolate, storageState, errors) {
    const mobile = await browser.newContext({
        baseURL,
        isMobile: true,
        hasTouch: true,
        viewport: { width: 390, height: 844 },
        storageState,
    });
    await mobile.route('**/*', isolate);
    mobile.on('weberror', (error) => errors.push(error.error().message));
    const phone = await mobile.newPage();
    phone.setDefaultTimeout(5000);
    const nav = phone.locator('.phone-nav');
    const at = (href) => nav.locator('a[href="' + href + '"]');
    const touch = await mobile.newCDPSession(phone);
    async function sendTouch(type, ...touchPoints) {
        await touch.send('Input.dispatchTouchEvent', { type, touchPoints });
    }
    async function center(href) {
        const rect = await at(href).boundingBox();
        return { x: rect.x + rect.width / 2, y: rect.y + rect.height / 2 };
    }
    async function slide(source, target, cancel = false) {
        const start = await center(source);
        const end = await center(target);
        await sendTouch('touchStart', start);
        await sendTouch('touchMove', { x: (end.x + start.x) / 2, y: end.y });
        await sendTouch('touchMove', end);
        await nav.locator('[data-preview][href="' + target + '"]').waitFor();
        assert.equal(new URL(phone.url()).pathname, '/' + source);
        await sendTouch(cancel ? 'touchCancel' : 'touchEnd');
        await phone.waitForURL('**/' + (cancel ? source : target));
        await nav.locator('[data-preview]').waitFor({ state: 'detached' });
        assert.equal(await nav.getAttribute('data-sliding'), null);
        assert.equal(await nav.locator('[aria-current]').getAttribute('href'), cancel ? source : target);
    }
    for (const [width, height, mode] of [
        [390, 844, 'no-preference'],
        [844, 390, 'reduce'],
        [320, 640, 'reduce'],
        [412, 915, 'no-preference'],
    ]) {
        await phone.setViewportSize({ width, height });
        await phone.emulateMedia({ reducedMotion: mode });
        await phone.goto('/boards');
        await at('boards').waitFor();
        if (mode === 'reduce') {
            assert.equal(await nav.evaluate((el) => parseFloat(getComputedStyle(el, '::before').transitionDuration)), 0);
        }
        await slide('boards', 'users', true);
        await slide('boards', 'search');
        const input = phone.locator('.results-head input');
        // Первое касание после быстрого сдвига должно активировать поле.
        await input.tap();
        await phone.waitForFunction(() => document.activeElement?.tagName === 'INPUT');
        await input.fill('Orchid');
        await phone.locator('.sr-row').first().waitFor();
        assert.equal(await input.inputValue(), 'Orchid');
        await phone.setViewportSize({ width: height, height: width });
        await phone.waitForFunction(([w, h]) => window.innerWidth === w && window.innerHeight === h, [height, width]);
        assert.equal(await input.inputValue(), 'Orchid');
        if (width <= 460) await nav.waitFor({ state: 'hidden' });
        await input.blur();
        await nav.waitFor();
        await at('users').tap();
        await phone.waitForURL('**/users');
        assert.equal(await phone.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
        console.log('Mobile', width, height, mode, 'OK');
    }
    await mobile.close();
}

// В Chromium подставляем параметры устройств Playwright. Клавиатуру имитирует
// уменьшение высоты рабочей области при сохранении размера и ориентации экрана.
async function checkPhoneSearch(browser, baseURL, isolate, storageState, errors, name) {
    const portrait = devices[name];
    const landscape = devices[name + ' landscape'];
    const mobile = await browser.newContext({ ...portrait, baseURL, storageState });
    try {
        await mobile.route('**/*', isolate);
        mobile.on('weberror', (error) => errors.push(error.error().message));
        const page = await mobile.newPage();
        page.setDefaultTimeout(10000);
        const client = await mobile.newCDPSession(page);
        const input = page.locator('.results-head input');
        const nav = page.locator('.phone-nav');
        async function resize(rotated, keyboardHeight) {
            const viewport = rotated ? landscape.viewport : portrait.viewport;
            const width = viewport.width;
            const height = viewport.height - keyboardHeight;
            const type = rotated ? 'landscapePrimary' : 'portraitPrimary';
            await client.send('Emulation.setDeviceMetricsOverride', {
                mobile: true, deviceScaleFactor: portrait.deviceScaleFactor, width, height,
                screenWidth: rotated ? portrait.screen.height : portrait.screen.width,
                screenHeight: rotated ? portrait.screen.width : portrait.screen.height,
                screenOrientation: { type, angle: rotated ? 90 : 0 },
            });
            await page.waitForFunction(([w, h, direction]) =>
                innerWidth === w && innerHeight === h && screen.orientation.type === direction,
                [width, height, rotated ? 'landscape-primary' : 'portrait-primary']);
            assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
        }
        await page.goto('/boards');
        await nav.locator('a[href="search"]').tap();
        await page.waitForURL('**/search');
        await input.tap();
        await page.locator('.results-head input:focus').waitFor();
        await resize(false, name === 'iPhone 13' ? 270 : 390);
        await nav.waitFor({ state: 'hidden' });
        await page.keyboard.insertText('Orchid');
        await page.locator('.sr-row').first().waitFor();
        assert.equal(await input.inputValue(), 'Orchid');
        await resize(true, 150);
        await nav.waitFor({ state: 'hidden' });
        assert.equal(await input.evaluate((el) => el === document.activeElement), true);
        assert.equal(await input.inputValue(), 'Orchid');
        await input.blur();
        await resize(true, 0);
        await nav.waitFor();
        assert.equal(await input.inputValue(), 'Orchid');
        await resize(false, 0);
        assert.equal(await input.inputValue(), 'Orchid');
        await nav.locator('a[href="users"]').tap();
        await page.waitForURL('**/users');
        console.log('Chromium', browser.version(), name, 'search, simulated keyboard and rotation OK');
    } finally {
        await mobile.close();
    }
}

module.exports = { run };

if (require.main === module) {
    const checkSpecNavigation = require('./spec-navigation.cjs');
    const { checkOpenCodeSettings } = require('./opencode-settings.cjs');
    run(async ({ page, context, browser, baseURL, isolate, errors, catalog }) => {
        await checkSpecNavigation({ page, task });
        await checkOpenCodeSettings({ page, board, catalog });
        await checkGit(page, context);
        await checkDesktop(page);
        const state = await context.storageState();
        await checkMobile(browser, baseURL, isolate, state, errors);
        for (const name of ['iPhone 13', 'Pixel 7']) {
            await checkPhoneSearch(browser, baseURL, isolate, state, errors, name);
        }
    }, { openCode: true }).catch((error) => {
        console.error(error);
        process.exitCode = 1;
    });
}
