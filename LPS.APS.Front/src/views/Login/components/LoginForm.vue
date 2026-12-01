<script setup lang="tsx">
import { reactive, ref, watch, onMounted, unref } from 'vue'
import { Form, FormSchema } from '@/components/Form'
import { useI18n } from '@/hooks/web/useI18n'
import { ElCheckbox, ElMessage } from 'element-plus'
import { useForm } from '@/hooks/web/useForm'
import { loginApi, getTestRoleApi, getAdminRoleApi } from '@/api/login'
import { useAppStore } from '@/store/modules/app'
import { usePermissionStore } from '@/store/modules/permission'
import { useRouter } from 'vue-router'
import type { RouteLocationNormalizedLoaded, RouteRecordRaw } from 'vue-router'
import { UserType } from '@/api/login/types'
import { useValidator } from '@/hooks/web/useValidator'
import { useUserStore } from '@/store/modules/user'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { BaseButton } from '@/components/Button'
import { APS_FALLBACK_HOME } from '@/constants'
import { isPathAllowed, resolveApsLandingPath } from '@/router/guard'

const { required } = useValidator()

const appStore = useAppStore()

const userStore = useUserStore()

const permissionStore = usePermissionStore()

const router = useRouter()

const { currentRoute, addRoute, push } = router

const apsAuth = useApsAuthStore()

const { t } = useI18n()

const rules = {
  username: [required()],
  password: [required()]
}

const schema = reactive<FormSchema[]>([
  {
    field: 'title',
    colProps: {
      span: 24
    },
    formItemProps: {
      slots: {
        default: () => {
          return <h2 class="text-2xl font-bold text-center w-[100%]">{t('login.login')}</h2>
        }
      }
    }
  },
  {
    field: 'username',
    label: t('login.username'),
    // value: 'admin',
    component: 'Input',
    colProps: {
      span: 24
    },
    componentProps: {
      placeholder: 'admin or test'
    }
  },
  {
    field: 'password',
    label: t('login.password'),
    // value: 'admin',
    component: 'InputPassword',
    colProps: {
      span: 24
    },
    componentProps: {
      style: {
        width: '100%'
      },
      placeholder: 'admin or test',
      // 按下enter键触发登录
      onKeydown: (_e: any) => {
        if (_e.key === 'Enter') {
          _e.stopPropagation() // 阻止事件冒泡
          signIn()
        }
      }
    }
  },
  {
    field: 'tool',
    colProps: {
      span: 24
    },
    formItemProps: {
      slots: {
        default: () => (
          <ElCheckbox v-model={remember.value} label={t('login.remember')} size="small" />
        )
      }
    }
  },
  {
    field: 'login',
    colProps: {
      span: 24
    },
    formItemProps: {
      slots: {
        default: () => (
          <BaseButton loading={loading.value} type="primary" class="w-[100%]" onClick={signIn}>
            {t('login.login')}
          </BaseButton>
        )
      }
    }
  }
])

const remember = ref(userStore.getRememberMe)

const initLoginInfo = () => {
  const loginInfo = userStore.getLoginInfo
  if (loginInfo) {
    const { username, password } = loginInfo
    setValues({ username, password })
  }
}
onMounted(() => {
  initLoginInfo()
})

const { formRegister, formMethods } = useForm()
const { getFormData, getElFormExpose, setValues } = formMethods

const loading = ref(false)

const redirect = ref<string>('')

watch(
  () => currentRoute.value,
  (route: RouteLocationNormalizedLoaded) => {
    redirect.value = route?.query?.redirect as string
  },
  {
    immediate: true
  }
)

/**
 * 登录后的落点（2026-11-25）
 *  - 原先无条件 push('/aps/overview') ⇒ 不持 aps.plan.view 的角色登录第一眼必然 403。
 *    改为「当前用户第一个有权进入的 APS 页」（有权进总览就先进总览 /aps/overview）。
 *  - 登录链接里带 redirect 时（未登录访问某页被拦），若该页**有权进**就尊重 redirect；
 *    无权进则退回落点解析（否则又是一次 403）。
 *  - 权限码随会话下发（/api/auth/me）⇒ 判定前必须先拿到 userInfo。
 */
const resolveLoginTarget = async (): Promise<string> => {
  if (!apsAuth.userInfo) {
    await apsAuth.loadUserInfo()
  }
  const ctx = { roles: apsAuth.roles, permissions: apsAuth.permissions }
  const redirectPath = (redirect.value || '').split('?')[0]
  if (redirectPath && isPathAllowed(router, redirectPath, ctx)) {
    return redirectPath
  }
  return resolveApsLandingPath(router, ctx) || APS_FALLBACK_HOME
}

// 登录
const signIn = async () => {
  const formRef = await getElFormExpose()
  await formRef?.validate(async (isValid) => {
    if (isValid) {
      loading.value = true
      const formData = await getFormData<UserType>()

      try {
        const res = await loginApi(formData)

        if (res) {
          // 切账号前清掉 apsAuth.userInfo，避免上一会话的 permissions / dataScope 残留
          // （permission.ts 守卫靠 !apsAuth.userInfo 决定是否调 /me，不清会导致新账号复用旧 userInfo）
          apsAuth.reset()
          // 是否记住我
          if (unref(remember)) {
            userStore.setLoginInfo({
              username: formData.username,
              password: formData.password
            })
          } else {
            userStore.setLoginInfo(undefined)
          }
          userStore.setRememberMe(unref(remember))
          userStore.setUserInfo(res.data)
          // 是否使用动态路由
          if (appStore.getDynamicRouter) {
            getRole()
          } else {
            await permissionStore.generateRoutes('static').catch(() => {})
            permissionStore.getAddRouters.forEach((route) => {
              addRoute(route as RouteRecordRaw) // 动态添加可访问路由表
            })
            permissionStore.setIsAddRouters(true)
            push({ path: await resolveLoginTarget() })
          }
        }
      } catch (err) {
        // 登录失败必须给用户一句可见的话（此前没有任何 catch，密码错误时页面毫无反应）。
        // `apsAuthApi.login` 已标 silent，错误提示只由这里出，不会与拦截器重复。
        ElMessage.error((err as Error)?.message || '登录失败，请重试')
      } finally {
        loading.value = false
      }
    }
  })
}

// 获取角色信息
const getRole = async () => {
  const formData = await getFormData<UserType>()
  const params = {
    roleName: formData.username
  }
  const res =
    appStore.getDynamicRouter && appStore.getServerDynamicRouter
      ? await getAdminRoleApi(params)
      : await getTestRoleApi(params)
  if (res) {
    const routers = res.data || []
    userStore.setRoleRouters(routers)
    appStore.getDynamicRouter && appStore.getServerDynamicRouter
      ? await permissionStore.generateRoutes('server', routers).catch(() => {})
      : await permissionStore.generateRoutes('frontEnd', routers).catch(() => {})

    permissionStore.getAddRouters.forEach((route) => {
      addRoute(route as RouteRecordRaw) // 动态添加可访问路由表
    })
    permissionStore.setIsAddRouters(true)
    push({ path: await resolveLoginTarget() })
  }
}
</script>

<template>
  <Form
    :schema="schema"
    :rules="rules"
    label-position="top"
    hide-required-asterisk
    size="large"
    class="dark:(border-1 border-[var(--el-border-color)] border-solid)"
    @register="formRegister"
  />
</template>
