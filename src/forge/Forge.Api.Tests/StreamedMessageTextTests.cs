// -----------------------------------------------------------------------
// <copyright file="StreamedMessageTextTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text;
using Forge.Api.Agents;
using Xunit;

/// <summary>
/// With streaming on, the Copilot SDK sends a message as deltas and then whole.
/// harness:DSH-M4 stage 7.4-e2e (2026-12-04) stored every generator message twice.
/// </summary>
public class StreamedMessageTextTests
{
    [Fact]
    public void A_streamed_message_is_kept_once()
    {
        var text = new StreamedMessageText();
        var output = new StringBuilder();

        output.Append(text.Delta("Next I'll check "));
        output.Append(text.Delta("activate.go."));
        output.Append(text.Message("Next I'll check activate.go."));
        output.Append(text.Delta("No filters exist."));
        output.Append(text.Message("No filters exist."));

        Assert.Equal("Next I'll check activate.go.No filters exist.", output.ToString());
    }

    [Fact]
    public void A_message_without_deltas_is_kept_whole()
    {
        var text = new StreamedMessageText();

        Assert.Equal("Done.", text.Message("Done."));
        Assert.Equal("Again.", text.Message("Again."));
    }

    [Fact]
    public void Text_the_deltas_missed_is_added()
    {
        var text = new StreamedMessageText();
        text.Delta("Adding a focused ");

        Assert.Equal("regression test.", text.Message("Adding a focused regression test."));
    }

    [Fact]
    public void A_whitespace_only_difference_adds_nothing()
    {
        var text = new StreamedMessageText();
        text.Delta("\nThe test passes.\n");

        Assert.Equal(string.Empty, text.Message("The test passes."));
    }

    [Fact]
    public void A_final_message_that_differs_from_the_deltas_is_kept()
    {
        var text = new StreamedMessageText();
        text.Delta("Draft wording");

        Assert.Equal("Final wording", text.Message("Final wording"));
    }
}