// https://nuxt.com/docs/api/configuration/nuxt-config
import {existsSync} from 'fs'
import {resolve} from 'path'

export default defineNuxtConfig({
    ssr: false,
    css: ['~/assets/css/main.css'],
    vite: {
        server: {
            proxy: {
                '/apphub': {
                    target: 'http://localhost:5000',
                    changeOrigin: true,
                    ws: true
                }
            }
        }
    },
    // Только для production-сборки (nuxt build/generate).
    // В dev-режиме этого блока быть не должно: nitro чистит output-папку при старте
    // и затирает wwwroot WPF-приложения.
    $production: {
        // Отдельная папка сборки, чтобы generate не ломал .nuxt запущенного dev-сервера.
        // Если .nuxt/tsconfig.app.json ещё нет (свежий клон или после очистки .nuxt),
        // собираем в .nuxt — иначе Vite (tsconfck) падает на ссылках из tsconfig.json.
        buildDir: existsSync(resolve(__dirname, '.nuxt/tsconfig.app.json')) ? '.nuxt-prod' : '.nuxt',
        nitro: {
            // Меняем папку, куда будут складываться публичные файлы
            output: {
                publicDir: resolve(__dirname, '../UkiChat/UkiChat/wwwroot')
            }
        }
    },

    compatibilityDate: '2025-07-15',
    devtools: {enabled: true},
    modules: ['@nuxt/ui', '@nuxt/eslint', '@nuxtjs/i18n'],
    i18n: {
        defaultLocale: 'ru',
        strategy: 'no_prefix',
        detectBrowserLanguage: false,
    }
})