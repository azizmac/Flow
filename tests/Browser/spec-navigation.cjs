// Запуск и зависимости описаны в tests/Browser/README.md.
const assert = require('node:assert/strict');

async function checkLayout(page, width, height, mode) {
    await page.setViewportSize({ width, height });
    await page.emulateMedia({ reducedMotion: mode });
    await page.waitForFunction(([w, h]) => innerWidth === w && innerHeight === h, [width, height]);
    const overflow = await page.locator('html, .spec-layout, .spec-work, .spec-document, .spec-version')
        .evaluateAll((nodes) => nodes.filter((el) => el.scrollWidth > el.clientWidth + 1)
            .map((el) => el.className || el.tagName));
    assert.deepEqual(overflow, [], 'Горизонтальное переполнение при ширине ' + width);
    if (mode === 'reduce') {
        const duration = await page.locator('.spec-version').first().evaluate((el) =>
            parseFloat(getComputedStyle(el).transitionDuration));
        assert.equal(duration, 0);
    }
}

async function checkSpecNavigation({ page, task }) {
    const viewport = page.viewportSize();
    const editor = '**/flow-editor.js*';
    let release;
    const pending = new Promise((resolve) => { release = resolve; });
    // Уходим из карточки, пока загрузка редактора комментариев заблокирована.
    // После завершения загрузки тот же circuit должен остаться работоспособным.
    await page.route(editor, async (route) => {
        await pending;
        await route.continue();
    });
    const section = page.locator('article #section-2');
    const current = page.locator('.spec-version[aria-current="page"]');
    try {
        await Promise.all([page.waitForRequest(editor), page.goto('/tasks/' + task)]);
        await page.getByRole('link', { name: 'ТЗ v1, раздел 2', exact: true }).click();
        await page.locator('article #section-2:focus').waitFor();
        assert.equal(new URL(page.url()).hash, '#section-2');
        assert.equal(await section.textContent(), 'Приёмка');
        assert.match(await current.textContent(), /Версия 1/);
    } finally {
        release();
    }
    await page.waitForFunction(() => !!window.flowEditor);
    await page.unroute(editor);

    const history = page.getByRole('complementary', { name: 'История версий' });
    assert.equal(await history.locator('.spec-version').count(), 2);
    await page.getByRole('link', { name: 'Перейти к версии 2' }).click();
    await section.filter({ hasText: 'Проверка истории' }).waitFor();
    assert.match(await current.textContent(), /Версия 2/);
    assert.equal(await page.locator('article').getByText(/Проверить переход/).count(), 0);
    assert.match(await page.locator('.spec-download').getAttribute('download'), /-v2\.md$/);
    for (const [width, height, mode] of [[320, 640, 'reduce'], [390, 844, 'no-preference'],
        [844, 390, 'reduce'], [1366, 768, 'no-preference']]) {
        await checkLayout(page, width, height, mode);
    }

    // Клавиатурный выбор в истории должен открывать старый текст и менять aria-current.
    await history.getByRole('link', { name: 'Новое ТЗ' }).focus();
    await page.keyboard.press('Tab');
    await page.keyboard.press('Tab');
    const older = history.locator('.spec-version:focus-visible');
    assert.match(await older.textContent(), /Версия 1/);
    assert.notEqual(await older.evaluate((el) => getComputedStyle(el).outlineStyle), 'none');
    await page.keyboard.press('Enter');
    await section.filter({ hasText: 'Приёмка' }).waitFor();
    assert.match(await current.textContent(), /Версия 1/);
    await history.getByRole('link', { name: 'Новое ТЗ' }).click();
    await page.getByRole('heading', { name: 'Новое ТЗ' }).waitFor();
    assert.equal(await current.count(), 0);
    assert.equal(await page.locator('#blazor-error-ui').isVisible(), false);
    await page.setViewportSize(viewport);
    console.log('Spec section, delayed editor, history, keyboard and responsive layout OK');
}

module.exports = checkSpecNavigation;

if (require.main === module) {
    const { run } = require('./git-mobile.cjs');
    run(checkSpecNavigation).catch((error) => {
        console.error(error);
        process.exitCode = 1;
    });
}
