import { normalizeSearchQueryText } from "@/lib/utils";
import type {
  IRevokeAccessPayload,
  IUpdateUserAccessControlPayload,
} from "@blocks-idp/iam/models/user";
import {
  IGetUserByIdPayload,
  IGetUserRolesPayload,
  IGetUsersPayload,
  IUpdateUserPayload,
} from "@blocks-idp/iam/models/user";
import { userService } from "@blocks-idp/iam/services/user.service";
import {
  useRetryUnlessClientError,
  type LoginPageQueryOptions,
} from "@blocks-idp/authentication/hooks/login-page-query-options";
import { isValidEmailFormat } from "@blocks-idp/iam/utils/email";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useCallback, useMemo } from "react";

export const useGetUsers = (
  option: IGetUsersPayload,
  queryOptions?: { enabled?: boolean },
) => {
  const { page, pageSize, projectKey, filter, sort } = option;

  const payload = useMemo(() => {
    if (!filter) {
      return { page, pageSize, sort };
    }
    return {
      page,
      pageSize,
      sort,
      filter: {
        ...filter,
        email: normalizeSearchQueryText(filter.email ?? ""),
        name: normalizeSearchQueryText(filter.name ?? ""),
      },
    };
  }, [
    page,
    pageSize,   
    filter, 
    sort,
  ]);

  return useQuery({
    queryKey: ["users", projectKey, payload],
    queryFn: () => userService.getUsers(payload),
    enabled: !!projectKey && (queryOptions?.enabled ?? true),
  });
};

export const useGetUser = (options?: { enabled?: boolean }) => {
  return useQuery({
    queryKey: ["userAPiNotinuse"],
    queryFn: async () => {
      const user = await userService.getUser();
      return user;
    },
    staleTime: Infinity,
    ...options,
  });
};

export const useGetMe = (options?: { enabled?: boolean }) => {
  const query = useQuery({
    queryKey: ["user"],
    queryFn: async () => {
      const user = await userService.me();
      return user;
    },
    // initialData: authStore.user ? { data: authStore.user } : undefined,
    staleTime: Infinity,
    ...options,
  });

  const userFound =
    query.data?.data != null && Object.keys(query.data.data).length > 0;

  return {
    ...query,
    userFound,
  };
};

export const useGetUserById = (
  options: IGetUserByIdPayload,
  queryOptions?: { enabled?: boolean; retry?: boolean },
) => {
  return useQuery({
    queryKey: ["user-by-id", options],
    queryFn: () => userService.getUserById(options),
    retry: queryOptions?.retry ?? false,
    enabled: queryOptions?.enabled,
  });
};

export const useCheckUserExists = (
  email: string,
  queryOptions?: { enabled?: boolean },
) => {
  const trimmed = email?.trim() ?? "";
  const isValidEmail = isValidEmailFormat(trimmed);
  return useQuery({
    queryKey: ["user-exists", trimmed.toLowerCase()],
    queryFn: () => userService.isUserExist(trimmed),
    enabled: isValidEmail && (queryOptions?.enabled ?? true),
    retry: false,
    staleTime: 30_000,
  });
};

export const useAddUser = () => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationKey: ["users", "add"],
    mutationFn: userService.addUser,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["users"] });
      queryClient.invalidateQueries({ queryKey: ["organizations"] });
      queryClient.invalidateQueries({ queryKey: ["user-by-id"] });
      queryClient.invalidateQueries({ queryKey: ["user"] });
      queryClient.invalidateQueries({ queryKey: ["user-roles"] });
      queryClient.invalidateQueries({ queryKey: ["user-permissions"] });
      queryClient.invalidateQueries({ queryKey: ["subscription-usage"] });
      queryClient.invalidateQueries({ queryKey: ["organization"] });
    },
  });
};

export const useUpdateUser = (options: {
  id: string;
  projectKey: string;
  own?: boolean;
}) => {
  const queryClient = useQueryClient();
  const { own = false, ...rest } = options;
  return useMutation({
    mutationKey: ["users", "update"],
    mutationFn: (payload: IUpdateUserPayload) =>
      own ? userService.updateMe(payload) : userService.updateUser(payload),
    onSuccess: () => {
      // Always refresh the cached profile so pages like /app/profile show
      // the updated name without a manual reload — `["user"]` is the query
      // key for `useGetMe`, and `["user-by-id"]` covers the user-detail view.
      queryClient.invalidateQueries({ queryKey: ["user"] });
      queryClient.invalidateQueries({ queryKey: ["user-by-id"] });
      // The console header (genesis-os `useGetUserInfo`) caches the signed-in
      // user under `["user-info"]`; refetching it also re-syncs its avatar store.
      if (own) {
        queryClient.invalidateQueries({ queryKey: ["user-info"] });
      }
      // The users-list pages keep the user's record too.
      queryClient.invalidateQueries({ queryKey: ["users"] });
      if (!own) {
        queryClient.invalidateQueries({ queryKey: ["user-by-id", rest] });
      }
    },
  });
};

export const useGetSignUpSetting = (
  tenantId?: string,
  options?: { enabled?: boolean } & LoginPageQueryOptions,
) => {
  const retry = useRetryUnlessClientError();
  return useQuery({
    queryKey: ["sign-up-setting", tenantId],
    queryFn: () => userService.getSignUpSetting(tenantId),
    retry,
    ...options,
  });
};

export const useSaveSignUpSetting = () => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationKey: ["sign-up-setting", "save"],
    mutationFn: userService.saveSignUpSetting,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["sign-up-setting"] });
    },
  });
};

export const useAddRolesAndPermissionToUser = (
  type?: "role" | "permission",
) => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationKey: ["users", "add roles and permissions"],
    mutationFn: userService.saveRolesAndPermissions,
    onSuccess: () => {
      if (type === "role") {
        queryClient.invalidateQueries({ queryKey: ["user-roles"] });
      }
      queryClient.invalidateQueries({ queryKey: ["user-permissions"] });
    },
  });
};

export const useGetUserRoles = (option: IGetUserRolesPayload) => {
  return useQuery({
    queryKey: ["user-roles", option],
    queryFn: () => userService.getUserRoles(option),
  });
};

export const useGetUserPermissions = (option: IGetUserRolesPayload) => {
  return useQuery({
    queryKey: ["user-permissions", option],
    queryFn: () => userService.getUserPermissions(option),
  });
};

export const useUpdateUserAccessControl = (option: {
  id: string;
  projectKey: string;
}) => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationKey: ["user", "access-control", option],
    mutationFn: (payload: Omit<IUpdateUserAccessControlPayload, "userId">) =>
      userService.updateUserAccessControl({ ...payload, userId: option.id }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["users"] });
      queryClient.invalidateQueries({ queryKey: ["user-by-id"] });
      queryClient.invalidateQueries({ queryKey: ["user"] });
      queryClient.invalidateQueries({ queryKey: ["user-roles"] });
      queryClient.invalidateQueries({ queryKey: ["user-permissions"] });
      queryClient.invalidateQueries({ queryKey: ["organizations"] });
      queryClient.invalidateQueries({ queryKey: ["organization"] });
    },
  });
};

export const useRevokeAccess = (option: { id: string }) => {
  const queryClient = useQueryClient();
  return useMutation({
    mutationKey: ["user", "revoke-access", option],
    mutationFn: (payload: Omit<IRevokeAccessPayload, "userId">) =>
      userService.revokeAccess({ ...payload, userId: option.id }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["users"] });
      queryClient.invalidateQueries({ queryKey: ["user-by-id"] });
      queryClient.invalidateQueries({ queryKey: ["user"] });
      queryClient.invalidateQueries({ queryKey: ["user-roles"] });
      queryClient.invalidateQueries({ queryKey: ["user-permissions"] });
      queryClient.invalidateQueries({ queryKey: ["organizations"] });
      queryClient.invalidateQueries({ queryKey: ["organization"] });
    },
  });
};

export const useUserRoles = (option: { id: string; projectKey: string }) => {
  const {
    isLoading: isUserLoading,
    isFetching,
    data: userData,
  } = useGetUserById(option);
  const { isLoading: isRolesLoading, data: rolesData } = useGetUserRoles({
    userId: option.id,
  });
  const { isPending, mutateAsync } = useUpdateUser(option);

  const slugs = useMemo(() => {
    if (!rolesData?.data) return [];
    return rolesData.data.map((item) => item.slug);
  }, [rolesData]);

  const addRoles = useCallback(
    (newSlugs: string[]) => {
      const rolesSlug = new Set([...slugs, ...newSlugs]);
      return mutateAsync({
        ...userData?.data,
        itemId: option.id,
        organizations: userData?.data?.organizationIds || [],
        roles: Array.from(rolesSlug),
        permissions: Object.values(userData?.data?.permissions || {}).flat(),
      });
    },
    [userData?.data, mutateAsync, option.id, slugs],
  );

  const deleteRoles = useCallback(
    (deletedSlugs: string[]) => {
      const restSlug = slugs.filter((slug) => !deletedSlugs.includes(slug));
      return mutateAsync({
        ...userData?.data,
        roles: restSlug,
        itemId: option.id,
        organizations: userData?.data?.organizationIds || [],
        permissions: Object.values(userData?.data?.permissions || {}).flat(),
      });
    },
    [slugs, userData?.data, mutateAsync, option.id],
  );



  return {
    isLoading: isUserLoading || isFetching || isRolesLoading,
    isPending,
    roles: rolesData?.data || [],
    slugs,
    addRoles,
    deleteRoles,
  };
};

export const useUserPermissions = (option: {
  userId: string;
  projectKey: string;
}) => {
  const {
    isLoading: isUserLoading,
    isFetching,
    data: userData,
  } = useGetUserById({
    id: option.userId,
    projectKey: option.projectKey,
  });
  const { isLoading: isPermissionsLoading, data: permissionsData } =
    useGetUserPermissions({
      userId: option.userId,
    });
  const { isPending, mutateAsync } = useUpdateUser({
    id: option.userId,
    projectKey: option.projectKey,
  });

  const resources = useMemo(() => {
    if (!permissionsData?.data) return [];
    return permissionsData.data.map((item) => item.resource);
  }, [permissionsData]);

  const addPermissions = useCallback(
    (newResources: string[]) => {
      const totalResources = new Set([...resources, ...newResources]);
      return mutateAsync({
        ...userData?.data,
        itemId: option.userId,
        organizations: userData?.data?.organizationIds || [],
        roles: Object.values(userData?.data?.roles || {}).flat(),
        permissions: Array.from(totalResources),
      });
    },
    [mutateAsync, option.userId, resources, userData?.data],
  );

  const deletePermissions = useCallback(
    (deletedResources: string[]) => {
      const restResources = resources.filter(
        (item) => !deletedResources.includes(item),
      );
      return mutateAsync({
        ...userData?.data,
        itemId: option.userId,
        organizations: userData?.data?.organizationIds || [],
        roles: Object.values(userData?.data?.roles || {}).flat(),
        permissions: restResources,
      });
    },
    [mutateAsync, option.userId, userData?.data,resources],
  );

  return {
    isLoading: isUserLoading || isFetching || isPermissionsLoading,
    isPending,
    permissions: permissionsData?.data || [],
    resources,
    addPermissions,
    deletePermissions,
  };
};
