const assert = require('node:assert/strict');
const { mkdirSync } = require('node:fs');
const { join } = require('node:path');

const question = 'Опиши регистрацию заявки на ремонт.';
const refinement = 'Укажи срок подтверждения заявки.';
const draft = 'Диспетчер регистрирует заявку на ремонт.';
const approved = 'Диспетчер подтверждает заявку за один рабочий день.';
const document = (text) => ({
    title: 'Заявки на ремонт', sections: [{ heading: 'Регистрация', text, sources: [] }], remarks: [],
});
const diagram = {
    nodes: [
        { id: 'start', label: 'Приём заявки' },
        { id: 'check', label: 'Проверка данных' },
        { id: 'end', label: 'Подтверждение заявки' },
    ],
    edges: [
        { from: 'start', to: 'check', label: 'Новая заявка' },
        { from: 'check', to: 'end', label: 'Данные верны' },
        { from: 'start', to: 'end', label: 'Заявка проверена' },
        { from: 'check', to: 'start', label: 'Нужны уточнения' },
    ],
};
const plan = {
    items: [{
        key: 'start', title: 'Добавить подтверждение заявки', description: 'Проверить срок подтверждения.',
        section: 2, type: 1, parentKey: null,
    }],
};
const calls = [
    { verb: 'Составь', model: 'gpt-test', variant: 'low', contains: [question], answer: document(draft) },
    { verb: 'Проверь', model: 'gpt-chat', variant: 'high', contains: [refinement, draft], answer: document(approved) },
    { verb: 'Построй', model: 'gpt-chat', variant: 'low', contains: [approved], answer: diagram },
    { verb: 'Разложи', model: 'gpt-chat', variant: 'high', contains: [approved], answer: plan },
];

async function body(request) {
    let text = '';
    request.setEncoding('utf8');
    for await (const chunk of request) {
        text += chunk;
        assert.ok(text.length <= 64000);
    }
    return JSON.parse(text);
}

// Проверяем контракт OpenCode v2 до возврата ответа. Тексты запросов не сохраняем.
function specSessions(directory) {
    let index = 0;
    let step = 'session';
    return {
        async respond(request, { pathname, searchParams }) {
            const call = calls[index];
            assert.ok(call);
            const id = 'ses_fixture_' + index;
            assert.equal(request.method, step === 'message' ? 'GET' : 'POST');
            assert.equal(pathname, step === 'session' ? '/api/session' : `/api/session/${id}/${step}`);
            if (step === 'session') {
                const { model, agent, permissions, location } = await body(request);
                assert.deepEqual(model, { providerID: 'openai', id: call.model, variant: call.variant });
                assert.equal(agent, 'plan');
                assert.deepEqual(permissions, [{ action: '*', resource: '*', effect: 'deny' }]);
                assert.equal(location.directory, directory);
                step = 'prompt';
                return { data: { id, model, agent, permissions } };
            }
            if (step === 'prompt') {
                const { text } = await body(request);
                assert.ok(text.startsWith(call.verb));
                assert.ok(call.contains.every((part) => text.includes(part)));
                step = 'wait';
                return { data: {} };
            }
            if (step === 'wait') {
                step = 'message';
                return { data: {} };
            }
            assert.equal(searchParams.get('type'), 'assistant');
            assert.equal(searchParams.get('order'), 'desc');
            assert.equal(searchParams.get('limit'), '1');
            step = 'session';
            index++;
            return { data: [{ content: [{ type: 'text', text: JSON.stringify(call.answer) }] }] };
        },
        verify() {
            assert.equal(index, calls.length, 'Не завершены все запросы ТЗ');
        },
    };
}

async function checkSpecGeneration(page, board) {
    const viewport = page.viewportSize();
    const form = page.locator('.spec-question');
    const input = page.locator('#spec-question');
    const button = (name) => page.getByRole('button', { name, exact: true });
    const field = (name) => page.getByRole('combobox', { name, exact: true });
    const select = async (label, name) => {
        await field(label).click();
        const option = page.getByRole('option', { name, exact: true });
        await option.waitFor();
        if (label === 'Модель') {
            assert.equal(await page.getByRole('option', { name: /lmstudio|disabled-test|unconfigured-test/ }).count(), 0);
        }
        await option.click();
    };
    const profile = async (model, level) => {
        await page.waitForFunction(([model, level]) =>
            document.querySelector('.run-picker [aria-label="Модель"]')?.value === model &&
            document.querySelector('.run-picker [aria-label="Уровень рассуждения"]')?.value === level, [model, level]);
        assert.equal(await page.locator('.run-picker').count(), 1);
    };
    const capture = async (name, focus) => {
        const folder = process.env.FLOW_QA_SCREENSHOTS;
        if (!folder) return;
        mkdirSync(folder, { recursive: true });
        await focus.scrollIntoViewIfNeeded();
        await page.screenshot({ path: join(folder, name + '.png'), animations: 'disabled' });
    };
    const checkLayout = async () => {
        const work = page.locator('.spec-work');
        assert.doesNotMatch(await work.innerText(), /Внешний провайдер/i);
        assert.equal(await work.locator('.spec-provider, [title*="Внешний провайдер"], [aria-label*="Внешний провайдер"]').count(), 0);
        const overflow = await page.locator('html, .spec-layout, .spec-work, .spec-question, .run-picker, .spec-diagram, .spec-plan')
            .evaluateAll((nodes) => nodes.filter((el) => el.scrollWidth > el.clientWidth + 1)
                .map((el) => el.className || el.tagName));
        assert.deepEqual(overflow, [], 'Горизонтальное переполнение на экране ТЗ');
    };
    const checkToolbar = async () => {
        const bounds = await form.locator('.run-model, .run-level, .spec-send').evaluateAll((controls) =>
            controls.map((el) => {
                const { y, width, height } = el.getBoundingClientRect();
                return { center: y + height / 2, width, height };
            }));
        assert.equal(bounds.length, 3);
        assert.ok(bounds.every(({ center }) => Math.abs(center - bounds[0].center) < 2), 'Панель должна занимать одну строку');
        assert.ok(bounds.every(({ width, height }) => width >= 44 && height >= 44), 'Мелкая цель касания');
        assert.ok(await field('Уровень рассуждения').evaluate((el) => el.scrollWidth <= el.clientWidth + 1),
            'Уровень рассуждения обрезан');
    };

    await page.goto(`/boards/${board}/specs`);
    await profile('gpt-test', 'High');
    await checkLayout();
    await input.fill(question);
    await select('Уровень рассуждения', 'Low');
    await profile('gpt-test', 'Low');
    await capture('01-draft-desktop', form);
    await page.setViewportSize({ width: 320, height: 640 });
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await checkLayout();
    await checkToolbar();
    await capture('02-draft-mobile', form);
    await select('Модель', 'openai/gpt-6-astra');
    await select('Уровень рассуждения', 'Medium');
    await profile('gpt-6-astra', 'Medium');
    await capture('02-medium-mobile', form);
    await checkLayout();
    await checkToolbar();
    await select('Модель', 'openai/gpt-test');
    await select('Уровень рассуждения', 'Low');
    await profile('gpt-test', 'Low');
    await input.focus();
    for (const control of [field('Модель'), field('Уровень рассуждения'), button('Создать черновик')]) {
        await page.keyboard.press('Tab');
        assert.ok(await control.evaluate((el) => el.matches(':focus-visible')));
    }
    await page.keyboard.press('Enter');
    await page.locator('.spec-document').filter({ hasText: draft }).waitFor();
    await select('Модель', 'openai/gpt-chat');
    await select('Уровень рассуждения', 'High');
    await profile('gpt-chat', 'High');
    await checkToolbar();
    await input.fill(refinement);
    await capture('03-refine-mobile', form);
    await input.press('Control+Enter');
    await page.locator('.spec-document').filter({ hasText: approved }).waitFor();
    await checkLayout();
    await button('Сохранить версию').click();
    await page.waitForURL(`**/boards/${board}/specs/*`);
    await page.locator('.spec-version[aria-current="page"]').filter({ hasText: 'Заявки на ремонт' }).waitFor();
    await profile('gpt-chat', 'High');
    await select('Уровень рассуждения', 'Low');
    await profile('gpt-chat', 'Low');
    await checkLayout();
    await capture('04-saved-mobile', form);
    await button('Построить диаграмму').click();
    const scheme = page.locator('.spec-diagram');
    await scheme.waitFor();
    for (const node of diagram.nodes) await scheme.getByText(node.label, { exact: true }).waitFor();
    assert.equal(await scheme.locator('.diagram-edge').count(), diagram.edges.length);
    const link = scheme.getByRole('link', { name: 'Скачать .drawio' });
    assert.equal(await link.getAttribute('download'), 'process.drawio');
    const exported = await link.evaluate((el) => {
        const bytes = Uint8Array.from(atob(el.href.split(',')[1]), (ch) => ch.charCodeAt(0));
        const xml = new DOMParser().parseFromString(new TextDecoder().decode(bytes), 'application/xml');
        const labels = new Map([...xml.querySelectorAll('mxGraphModel mxCell[vertex]')]
            .map((cell) => [cell.id, cell.getAttribute('value')]));
        return [...xml.querySelectorAll('mxGraphModel mxCell[edge]')].map((cell) => ({
            from: labels.get(cell.getAttribute('source')),
            to: labels.get(cell.getAttribute('target')),
            label: cell.getAttribute('value'),
        }));
    });
    const nodeName = (id) => diagram.nodes.find((node) => node.id === id).label;
    assert.deepEqual(exported, diagram.edges.map(({ from, to, label }) => ({ from: nodeName(from), to: nodeName(to), label })));
    await checkLayout();
    await capture('05-diagram-mobile', scheme);
    await button('Закрыть схему').click();
    await select('Уровень рассуждения', 'High');
    await profile('gpt-chat', 'High');
    await button('Предложить задачи').click();
    const row = page.locator('.spec-plan .plan-row').filter({ hasText: plan.items[0].title });
    await row.waitFor();
    const section = row.getByRole('link', { name: 'Регистрация' });
    assert.ok((await section.getAttribute('href')).endsWith('#section-2'));
    await checkLayout();
    await capture('06-plan-mobile', row);
    assert.equal(await page.locator('#blazor-error-ui').isVisible(), false);
    await page.setViewportSize(viewport);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    console.log('OpenCode spec draft, refinement, saved version, diagram, plan, Tab/Enter and 320px layout OK');
}

module.exports = { specSessions, checkSpecGeneration };
