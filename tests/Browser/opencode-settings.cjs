// Локальный каталог OpenCode v2. Тест не создаёт сессий и не обращается к провайдерам.
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { once } = require('node:events');
const { createServer } = require('node:http');

async function serveCatalog() {
    const password = randomUUID();
    const authorization = 'Basic ' + Buffer.from('opencode:' + password).toString('base64');
    const directory = '/workspaces';
    const model = (providerID, id, ...variants) => ({
        providerID, id, name: id, enabled: true, status: 'active', type: 'chat',
        variants: variants.map((id) => ({ id })),
    });
    const data = [
        model('lmstudio', 'local-test'),
        model('openai', 'gpt-6-astra', 'medium'),
        model('openai', 'gpt-test', 'low', 'high', 'xhigh'),
        { ...model('openai', 'disabled-test'), enabled: false },
        model('other', 'unconfigured-test'),
    ];
    let requests = 0;
    let rejected = 0;
    let available = true;
    const server = createServer((request, response) => {
        const { pathname, searchParams } = new URL(request.url, 'http://127.0.0.1');
        if (request.method !== 'GET' || pathname !== '/api/model' ||
            searchParams.get('types') !== 'chat' || searchParams.get('location[directory]') !== directory ||
            request.headers.authorization !== authorization) {
            rejected++;
            response.writeHead(400).end();
            return;
        }
        requests++;
        if (!available) {
            response.writeHead(503).end();
            return;
        }
        response.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ data }));
    });
    server.listen(0, '127.0.0.1');
    await once(server, 'listening');
    return {
        environment: {
            OpenCode__Enabled: 'true',
            OpenCode__BaseUrl: 'http://127.0.0.1:' + server.address().port,
            OpenCode__Username: 'opencode',
            OpenCode__Password: password,
            OpenCode__ProviderId: 'lmstudio',
            OpenCode__ModelId: 'local-test',
            OpenCode__SubscriptionProviderId: 'openai',
            OpenCode__SubscriptionModelId: 'gpt-6-astra',
            Repositories__AgentWorkspaceRoot: directory,
        },
        setAvailable(value) { available = value; },
        verify() {
            assert.ok(requests > 0, 'Flow не запросил каталог OpenCode');
            assert.equal(rejected, 0, 'Неожиданный запрос к OpenCode');
        },
        close() {
            server.close();
            server.closeAllConnections();
        },
    };
}

async function checkOpenCodeSettings({ page, board, catalog }) {
    const viewport = page.viewportSize();
    const settings = page.locator('.settings-body');
    const field = (label) => settings.getByRole('combobox', { name: label, exact: true });
    const selected = (label, text) => page.waitForFunction(([label, text]) => {
        const input = document.querySelector(`.settings-body [aria-label="${label}"]`);
        return input?.value === text;
    }, [label, text]);
    const choose = async (label, text) => {
        // Проект меняется в URL. После выбора дождёмся замены формы предыдущего проекта.
        const previous = label === 'Проект' ? await field('Режим OpenCode').elementHandle() : null;
        await field(label).click();
        const menu = page.getByRole('listbox');
        const option = menu.getByRole('option', { name: text, exact: label !== 'Проект' });
        await option.waitFor();
        if (label === 'Модель') {
            assert.equal(await menu.getByText(/disabled-test|unconfigured-test|lmstudio/).count(), 0);
        }
        await option.click();
        await previous?.waitForElementState('hidden');
        await selected(label, text);
    };
    const saveButton = settings.getByRole('button', { name: 'Сохранить', exact: true });
    const activateNext = async (before, next) => {
        await before.focus();
        await page.keyboard.press('Tab');
        assert.ok(await next.evaluate((el) => el.matches(':focus-visible') && getComputedStyle(el).outlineStyle !== 'none'),
            'Нет видимого клавиатурного фокуса на ' + await next.innerText());
        await page.keyboard.press('Enter');
    };
    const save = async (keyboard = false) => {
        if (keyboard) await activateNext(field('Уровень рассуждения'), saveButton);
        else await saveButton.click();
        await page.getByText('Настройки OpenCode сохранены').waitFor();
    };
    const profile = async (project, level) => {
        await selected('Проект', project);
        await selected('Режим OpenCode', 'По подписке');
        await selected('Модель', 'openai/gpt-test');
        await selected('Уровень рассуждения', level);
    };

    await page.locator('.sb-item[title="Настройки"]').click();
    const tab = page.getByRole('tab', { name: 'OpenCode' });
    await activateNext(page.getByRole('tab', { name: 'Интерфейс' }), tab);
    await page.waitForURL('**/settings?tab=opencode*');
    await field('Проект').waitFor();
    if (!(await field('Проект').inputValue()).includes('Стенд Git')) await choose('Проект', 'Стенд Git');
    await selected('Режим OpenCode', 'Локальная модель');
    await settings.getByText('Для этой модели выбор уровня рассуждения недоступен.').waitFor();
    await choose('Режим OpenCode', 'По подписке');
    await settings.getByRole('alert').filter({ hasText: 'внешнему провайдеру' }).waitFor();
    await choose('Модель', 'openai/gpt-test');
    await choose('Уровень рассуждения', 'High');
    await save(true);
    await page.reload();
    await profile('Стенд Git', 'High');

    await page.setViewportSize({ width: 320, height: 640 });
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await choose('Проект', 'Другой проект');
    await selected('Режим OpenCode', 'Локальная модель');
    await selected('Модель', 'По умолчанию · lmstudio/local-test');
    await choose('Режим OpenCode', 'По подписке');
    await choose('Модель', 'openai/gpt-test');
    await choose('Уровень рассуждения', 'Low');
    await save();
    await page.reload();
    await profile('Другой проект', 'Low');
    assert.equal(await tab.evaluate((el) => getComputedStyle(el, '::after').transform), 'none');
    assert.ok((await saveButton.boundingBox()).height >= 44);
    assert.ok(await page.evaluate(() =>
        document.documentElement.scrollWidth <= innerWidth &&
        [...document.querySelectorAll('.settings, .settings-body, .settings-body .side-card, .settings-body .ds-select')]
            .every((el) => el.scrollWidth <= el.clientWidth + 1)));

    await page.goto(`/settings?tab=opencode&boardId=${randomUUID()}`);
    await settings.getByRole('alert').filter({ hasText: 'Проект недоступен' }).waitFor();
    assert.equal(await field('Режим OpenCode').count(), 0);

    await page.goto(`/boards/${board}/repositories`);
    const link = page.getByRole('link', { name: 'Настройки OpenCode' });
    await link.waitFor();
    await page.getByRole('heading', { name: 'Привязать репозиторий' }).waitFor();
    assert.match(await page.locator('.repo-agent .agent-model').innerText(), /openai\/gpt-test · High/);
    assert.equal(await page.locator('[aria-label="Режим OpenCode"]').count(), 0);
    await link.click();
    await page.waitForURL(`**/settings?tab=opencode&boardId=${board}`);
    await profile('Стенд Git', 'High');
    catalog.setAvailable(false);
    await page.reload();
    await settings.getByText(/OpenCode не вернул полный список/).waitFor();
    assert.ok(await saveButton.isDisabled());
    catalog.setAvailable(true);
    await settings.getByRole('button', { name: 'Обновить список' }).click();
    await settings.getByText(/OpenCode не вернул полный список/).waitFor({ state: 'hidden' });
    await profile('Стенд Git', 'High');
    assert.equal(await page.locator('#blazor-error-ui').isVisible(), false);
    catalog.verify();
    await page.setViewportSize(viewport);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    console.log('OpenCode model, High/Low, project isolation, reload, repositories and 320px layout OK');
}

module.exports = { serveCatalog, checkOpenCodeSettings };

if (require.main === module) {
    const { run } = require('./git-mobile.cjs');
    run(checkOpenCodeSettings, { openCode: true }).catch((error) => {
        console.error(error);
        process.exitCode = 1;
    });
}
