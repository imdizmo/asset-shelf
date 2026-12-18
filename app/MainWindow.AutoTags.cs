namespace AssetShelf;

// Tags guessed from the assets' pictures (Item.AutoTags, made by `shelf-meaning tags`) in the tag list: one switch at
// the top of the Tags group shows or hides them. Hidden, a guess is neither listed nor counted as having the tag;
// the search box still finds an asset by it.
public sealed partial class MainWindow
{
    private Library? _autoTagsOf;  // the library _anyAutoTags was worked out for
    private bool _anyAutoTags;

    /// <summary>The asset's tags as the tag list counts them: without the guessed ones while those are hidden.</summary>
    private IEnumerable<string> TagsListed(Item i) => _settings.HideAutoTags ? i.RealTags : i.Tags;

    /// <summary>Whether a chosen tag lets the asset through: a hidden guess does not count, so the number on a tag's
    /// chip is the number of assets shown after clicking it.</summary>
    private bool HasTag(Item i, string tag) =>
        i.Tags.Contains(tag) && !(_settings.HideAutoTags && i.AutoTags.Contains(tag, StringComparer.OrdinalIgnoreCase));

    /// <summary>The switch, above the tags, when the library has any guessed tag at all.</summary>
    private void AddAutoTagsRow()
    {
        if (!ReferenceEquals(_autoTagsOf, _lib))
        {
            _autoTagsOf = _lib;
            _anyAutoTags = _lib.Items.Any(i => i.AutoTags.Count > 0);
        }

        if (!_anyAutoTags)
        {
            return;
        }

        int n = _shown.Count(i => i.AutoTags.Count > 0);
        _tagsGroup.Body.Children.Insert(0, new CheckRow("Guessed from pictures", $"{n:N0}", !_settings.HideAutoTags,
            $"Tags the meaning add-on guessed from the assets' pictures ({n:N0} of the assets shown have one). Untick to list only tags from names, folders and store pages.",
            on =>
            {
                _settings.HideAutoTags = !on;
                _settings.Save();
                _similar = null;  // a Find similar grid would swallow the refresh: the tag list is redrawn in the usual grid
                Refresh();
            }));
    }
}
