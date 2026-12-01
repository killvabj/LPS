<!--
  APS V1 4号位 — 403 无权限页

  2026-11-25：「返回首页」原先 push(permissionStore.addRouters[0]) ⇒ 落到框架 mock 演示页
  /dashboard/analysis（既不是 APS 页，也违反「页面不得有假数据」），且无权用户点完还是进不去。
  ⇒ 改为「当前用户第一个有权进入的 APS 页」（有权进总览就先进总览 /aps/overview），
    一个 APS 页都进不去时兜底到个人中心（恒可进），避免 403 ↔ 403 死循环。
-->
<script setup lang="ts">
import { Error } from '@/components/Error'
import { useRouter } from 'vue-router'
import { useApsAuthStore } from '@/store/modules/aps/auth'
import { resolveApsLandingPath } from '@/router/guard'
import { APS_FALLBACK_HOME } from '@/constants'

const router = useRouter()

const apsAuth = useApsAuthStore()

const errorClick = (): void => {
  const path = resolveApsLandingPath(router, {
    roles: apsAuth.roles,
    permissions: apsAuth.permissions
  })
  router.push(path || APS_FALLBACK_HOME)
}
</script>

<template>
  <Error type="403" @error-click="errorClick" />
</template>
