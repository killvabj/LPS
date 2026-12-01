/**
 * APS V1 4号位 — Vite 构建配置
 *
 * 定位：dev server（端口 4001，`host: 0.0.0.0` ⇒ 内网可访问）+ 构建配置。
 *
 * 2026-11-27：新增 `/aps-api` 代理规则（**仅当 `VITE_APS_API_BASE_URL` 是相对路径时启用**）。
 *   - 起因：APS 基址默认是绝对地址 `https://localhost:7044` ⇒ 别人从他自己的电脑访问
 *     本机 dev server（http://10.116.3.123:4001）时，页面里的请求会打向**他自己电脑**的
 *     7044 ⇒ 只看得到页面壳、拿不到任何数据。
 *   - 做法：把基址改成同源相对路径 `/aps-api`（见 **本地** `.env.base.local`，不入库），
 *     APS 请求回到本机 dev server，再由此转发到本机后端 ⇒ 同事零安装、无跨域、无证书告警。
 *   - ⚠️ 绝对地址模式下本规则**不生效**，团队其它成员的 dev 行为完全不变。
 */

import { resolve } from 'path'
import { loadEnv } from 'vite'
import type { UserConfig, ConfigEnv } from 'vite'
import Vue from '@vitejs/plugin-vue'
import VueJsx from '@vitejs/plugin-vue-jsx'
import progress from 'vite-plugin-progress'
import EslintPlugin from 'vite-plugin-eslint'
import { ViteEjsPlugin } from 'vite-plugin-ejs'
import { viteMockServe } from 'vite-plugin-mock'
import PurgeIcons from 'vite-plugin-purge-icons'
import ServerUrlCopy from 'vite-plugin-url-copy'
import VueI18nPlugin from '@intlify/unplugin-vue-i18n/vite'
import { createSvgIconsPlugin } from 'vite-plugin-svg-icons'
import { createStyleImportPlugin, ElementPlusResolve } from 'vite-plugin-style-import'
import UnoCSS from 'unocss/vite'
import { visualizer } from 'rollup-plugin-visualizer'

const root = process.cwd()

function pathResolve(dir: string) {
  return resolve(root, '.', dir)
}

export default ({ command, mode }: ConfigEnv): UserConfig => {
  let env = {} as any
  const isBuild = command === 'build'
  if (!isBuild) {
    env = loadEnv(process.argv[3] === '--mode' ? process.argv[4] : process.argv[3], root)
  } else {
    env = loadEnv(mode, root)
  }
  return {
    base: env.VITE_BASE_PATH,
    plugins: [
      Vue({
        script: {
          defineModel: true
        }
      }),
      VueJsx(),
      ServerUrlCopy(),
      progress(),
      env.VITE_USE_ALL_ELEMENT_PLUS_STYLE === 'false'
        ? createStyleImportPlugin({
            resolves: [ElementPlusResolve()],
            libs: [
              {
                libraryName: 'element-plus',
                esModule: true,
                resolveStyle: (name) => {
                  if (name === 'click-outside') {
                    return ''
                  }
                  return `element-plus/es/components/${name.replace(/^el-/, '')}/style/css`
                }
              }
            ]
          })
        : undefined,
      EslintPlugin({
        cache: false,
        failOnWarning: false,
        failOnError: false,
        include: ['src/**/*.vue', 'src/**/*.ts', 'src/**/*.tsx']
      }),
      VueI18nPlugin({
        runtimeOnly: true,
        compositionOnly: true,
        include: [resolve(__dirname, 'src/locales/**')]
      }),
      createSvgIconsPlugin({
        iconDirs: [pathResolve('src/assets/svgs')],
        symbolId: 'icon-[dir]-[name]',
        svgoOptions: true
      }),
      PurgeIcons(),
      env.VITE_USE_MOCK === 'true'
        ? viteMockServe({
            ignore: /^\_/,
            mockPath: 'mock',
            localEnabled: !isBuild,
            prodEnabled: isBuild,
            injectCode: `
          import { setupProdMockServer } from '../mock/_createProductionServer'

          setupProdMockServer()
          `
          })
        : undefined,
      ViteEjsPlugin({
        title: env.VITE_APP_TITLE
      }),
      UnoCSS()
    ],

    css: {
      preprocessorOptions: {
        less: {
          additionalData: '@import "./src/styles/variables.module.less";',
          javascriptEnabled: true
        }
      }
    },
    resolve: {
      extensions: ['.mjs', '.js', '.ts', '.jsx', '.tsx', '.json', '.less', '.css'],
      alias: [
        {
          find: 'vue-i18n',
          replacement: 'vue-i18n/dist/vue-i18n.cjs.js'
        },
        {
          find: /\@\//,
          replacement: `${pathResolve('src')}/`
        },
        {
          find: /\@vendor\//,
          replacement: `${pathResolve('vendor')}/`
        }
      ]
    },
    esbuild: {
      pure: env.VITE_DROP_CONSOLE === 'true' ? ['console.log'] : undefined,
      drop: env.VITE_DROP_DEBUGGER === 'true' ? ['debugger'] : undefined
    },
    build: {
      target: 'es2015',
      outDir: env.VITE_OUT_DIR || 'dist',
      sourcemap: env.VITE_SOURCEMAP === 'true',
      rollupOptions: {
        plugins: env.VITE_USE_BUNDLE_ANALYZER === 'true' ? [visualizer()] : undefined,
        output: {
          manualChunks: {
            'vue-chunks': ['vue', 'vue-router', 'pinia', 'vue-i18n'],
            'element-plus': ['element-plus'],
            'wang-editor': ['@wangeditor/editor', '@wangeditor/editor-for-vue'],
            echarts: ['echarts', 'echarts-wordcloud']
          }
        }
      },
      cssCodeSplit: !(env.VITE_USE_CSS_SPLIT === 'false'),
      cssTarget: ['chrome31']
    },
    server: {
      port: 4001,
      proxy: {
        // 局域网共享（2026-11-27）：**仅当 APS 基址是相对路径时才启用**。
        // 场景：同事从自己的电脑访问 http://<本机内网IP>:4001 —— 若基址是绝对地址
        // （默认 https://localhost:7044），他的浏览器会打向**他自己电脑**的 7044 ⇒ 只有页面壳、没有数据。
        // ⇒ 基址改 `/aps-api`（见 .env.base.local）后，APS 请求同源回本机 dev server，再由此转发到本机后端：
        //   同事零安装、无跨域、无自签证书告警（本机 Node 侧 secure:false）。
        // ⚠️ 绝对地址模式下本条**不生效**，团队其它人行为不变。
        ...(typeof env.VITE_APS_API_BASE_URL === 'string' &&
        env.VITE_APS_API_BASE_URL.startsWith('/')
          ? {
              '/aps-api': {
                target: env.VITE_APS_API_PROXY_TARGET || 'https://localhost:7044',
                changeOrigin: true,
                secure: false,
                // '/aps-api/api/xxx' → '/api/xxx'（后端路由本身带 /api 前缀）
                rewrite: (p: string) => p.replace(/^\/aps-api/, '')
              }
            }
          : {}),
        '/api': {
          // 后端 LPS.APS.Web（4号位前端→3号位/2号位服务的唯一入口）
          target: env.VITE_API_TARGET || 'http://127.0.0.1:5000',
          changeOrigin: true,
          rewrite: (path) => path.replace(/^\/api/, '')
        }
      },
      hmr: {
        overlay: false
      },
      host: '0.0.0.0'
    },
    optimizeDeps: {
      include: [
        'vue',
        'vue-router',
        'vue-types',
        'element-plus/es/locale/lang/zh-cn',
        'element-plus/es/locale/lang/en',
        '@iconify/iconify',
        '@vueuse/core',
        'axios',
        'qs',
        'echarts',
        'echarts-wordcloud',
        'qrcode',
        '@wangeditor/editor',
        '@wangeditor/editor-for-vue',
        'vue-json-pretty',
        '@zxcvbn-ts/core',
        'dayjs',
        'cropperjs'
      ]
    }
  }
}
