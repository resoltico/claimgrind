import { recommendedActions, replyKinds } from "../../contracts/client.ts";

/**
 * @param {Readonly<Record<string, unknown>>} declaration
 * @param {string} message
 * @returns {import("eslint").Rule.RuleModule}
 */
const declaredTokens = (declaration, message) => {
  const tokens = new Set(Object.keys(declaration));
  return {
    create(context) {
      return {
        Literal(node) {
          if (typeof node.value === "string" && tokens.has(node.value)) {
            context.report({ node, message });
          }
        },
        TemplateElement(node) {
          if (typeof node.value.cooked === "string" && tokens.has(node.value.cooked)) {
            context.report({ node, message });
          }
        },
      };
    },
  };
};

export default {
  rules: {
    "reply-kind": declaredTokens(
      replyKinds,
      "Use the generated reply kinds and change consequences.",
    ),
    "recommended-action": declaredTokens(
      recommendedActions,
      "Use the generated recommended-action properties.",
    ),
  },
};
