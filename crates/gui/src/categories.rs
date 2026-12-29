//! Category tree model for the sidebar.
//!
//! Categories are relative paths such as `Dalamud Plugins/Punish`. The sidebar
//! shows them as a collapsible tree where each node counts every repository in
//! its subtree, and selecting a node filters to that whole subtree.
use std::collections::BTreeMap;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Node {
    /// Full relative category path; empty for repositories in the library root.
    pub path: String,
    pub label: String,
    pub depth: usize,
    pub count: usize,
    pub has_children: bool,
}

/// Whether `category` lies inside `parent` (case-insensitive, Windows semantics).
/// The empty parent means "directly in the library root", not "everything".
pub fn category_contains(parent: &str, category: &str) -> bool {
    if parent.is_empty() {
        return category.is_empty();
    }
    category.eq_ignore_ascii_case(parent)
        || category.get(..parent.len() + 1).is_some_and(|head| {
            // Check the separator first: it guarantees `parent.len()` is a char boundary.
            head.ends_with('/') && head[..parent.len()].eq_ignore_ascii_case(parent)
        })
}

/// Builds depth-first ordered nodes from configured and discovered categories.
pub fn tree<'a>(
    configured: impl IntoIterator<Item = &'a str>,
    repo_categories: &[&'a str],
) -> Vec<Node> {
    // Key: lowercase segments for case-insensitive DFS order; value: display path.
    let mut paths: BTreeMap<Vec<String>, String> = BTreeMap::new();
    for cat in configured
        .into_iter()
        .chain(repo_categories.iter().copied())
    {
        if cat.is_empty() {
            paths.entry(Vec::new()).or_default();
            continue;
        }
        let segments: Vec<&str> = cat.split('/').filter(|s| !s.is_empty()).collect();
        for depth in 1..=segments.len() {
            let display = segments[..depth].join("/");
            let key = segments[..depth]
                .iter()
                .map(|s| s.to_lowercase())
                .collect::<Vec<_>>();
            paths.entry(key).or_insert(display);
        }
    }
    let keys: Vec<_> = paths.keys().cloned().collect();
    paths
        .into_iter()
        .map(|(key, path)| {
            let has_children = !key.is_empty()
                && keys
                    .iter()
                    .any(|k| k.len() > key.len() && k.starts_with(&key));
            Node {
                count: repo_categories
                    .iter()
                    .filter(|c| category_contains(&path, c))
                    .count(),
                label: path.rsplit('/').next().unwrap_or_default().to_owned(),
                depth: key.len().saturating_sub(1),
                has_children,
                path,
            }
        })
        .collect()
}

/// Nodes whose ancestors are all expanded.
#[cfg(test)]
pub fn visible<'a>(nodes: &'a [Node], collapsed: &[String]) -> Vec<&'a Node> {
    nodes
        .iter()
        .filter(|n| {
            !collapsed.iter().any(|c| {
                !c.is_empty() && !n.path.eq_ignore_ascii_case(c) && category_contains(c, &n.path)
            })
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn builds_counted_depth_first_tree_and_hides_collapsed_descendants() {
        let repos = [
            "Dalamud Plugins",
            "Dalamud Plugins/Punish",
            "Dalamud Plugins/Punish",
            "dalamud plugins/CombatReborn",
            "Utils",
            "",
        ];
        let nodes = tree(["Empty/Leaf"], &repos);
        let shown: Vec<_> = nodes
            .iter()
            .map(|n| (n.path.as_str(), n.depth, n.count, n.has_children))
            .collect();
        assert_eq!(
            shown,
            vec![
                ("", 0, 1, false),
                ("Dalamud Plugins", 0, 4, true),
                ("dalamud plugins/CombatReborn", 1, 1, false),
                ("Dalamud Plugins/Punish", 1, 2, false),
                ("Empty", 0, 0, true),
                ("Empty/Leaf", 1, 0, false),
                ("Utils", 0, 1, false),
            ]
        );
        let collapsed = vec!["DALAMUD PLUGINS".to_string()];
        let visible: Vec<_> = visible(&nodes, &collapsed)
            .into_iter()
            .map(|n| n.path.as_str())
            .collect();
        assert_eq!(
            visible,
            vec!["", "Dalamud Plugins", "Empty", "Empty/Leaf", "Utils"]
        );
    }

    #[test]
    fn subtree_membership_is_case_insensitive_and_segment_aware() {
        assert!(category_contains("tools", "Tools"));
        assert!(category_contains("tools", "TOOLS/rg"));
        assert!(!category_contains("tools", "toolsmith"));
        assert!(!category_contains("tools", "web/tools"));
        assert!(category_contains("", ""));
        assert!(!category_contains("", "tools"));
    }
}
